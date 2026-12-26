// The child of a multithreaded process must not return to managed code or
// acquire locks that another thread held at fork.
#define _GNU_SOURCE
#define _DARWIN_C_SOURCE
#include "pty_api.h"
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <poll.h>
#include <pthread.h>
#include <signal.h>
#include <stdlib.h>
#include <sys/ioctl.h>
#include <sys/resource.h>
#include <sys/wait.h>
#include <unistd.h>
#ifdef __APPLE__
#include <libproc.h>
#include <sys/proc_info.h>
#include <sys/sysctl.h>
#else
#include <dirent.h>
#endif
#ifdef __linux__
#include <sys/syscall.h>
#endif

#define API __attribute__((visibility("default")))

static int set_flags(int fd, int nonblocking)
{
    if (fcntl(fd, F_SETFD, FD_CLOEXEC) < 0)
        return -1;
    return nonblocking ? fcntl(fd, F_SETFL, O_NONBLOCK) : 0;
}

// Keep both ends out of the way of dup2 even in a GUI process with no stdio.
static int make_pipe(int ends[2], int nonblocking)
{
#ifdef __linux__
    if (pipe2(ends, O_CLOEXEC | (nonblocking ? O_NONBLOCK : 0)) < 0)
#else
    if (pipe(ends) < 0)
#endif
        return errno;
    for (int i = 0; i < 2; i++) {
        if (ends[i] < 3) {
            int fd = fcntl(ends[i], F_DUPFD_CLOEXEC, 3);
            if (fd < 0)
                goto fail;
            close(ends[i]);
            ends[i] = fd;
        }
#ifndef __linux__
        if (set_flags(ends[i], nonblocking) < 0)
            goto fail;
#endif
    }
    return 0;

fail: {
        int error = errno;
        close(ends[0]);
        close(ends[1]);
        return error;
    }
}

static void reap(pid_t pid)
{
    while (waitpid(pid, NULL, 0) < 0 && errno == EINTR) {}
}

// Read the child's descriptor table directly. A parent snapshot races other
// threads opening files, and opendir/readdir can allocate after fork.
#ifdef __linux__
static int close_proc_fds(void)
{
    int dir = open("/proc/self/fd", O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    if (dir < 0)
        return -1;
    _Alignas(struct dirent64) char entries[4096];
    for (;;) {
        long n = syscall(SYS_getdents64, dir, entries, sizeof(entries));
        if (n < 0 && errno == EINTR)
            continue;
        if (n <= 0) {
            close(dir);
            return (int)n;
        }
        for (long offset = 0; offset < n;) {
            struct dirent64 *entry = (struct dirent64 *)(entries + offset);
            offset += entry->d_reclen;
            int fd = 0;
            for (const char *p = entry->d_name; *p >= '0' && *p <= '9'; p++)
                fd = fd * 10 + (*p - '0');
            if (fd >= 4 && fd != dir)
                close(fd);
        }
    }
}
#endif

static int descriptor_limit(void)
{
#ifdef __APPLE__
    // Darwin's soft limit can be unlimited or lower than an inherited fd.
    int limit;
    size_t size = sizeof(limit);
    if (sysctlbyname("kern.maxfilesperproc", &limit, &size, NULL, 0) == 0)
        return limit;
#endif
    struct rlimit files;
    if (getrlimit(RLIMIT_NOFILE, &files) == 0 && files.rlim_max <= INT_MAX)
        return (int)files.rlim_max;
    return -1;
}

#ifdef __APPLE__
// Query the child's open descriptors directly so startup stays O(open fds)
// even when kern.maxfilesperproc is large, and mark them CLOEXEC instead of
// closing guarded descriptors.
static int close_darwin_fds(struct proc_fdinfo *buf, int buf_bytes)
{
    struct proc_fdinfo stack[256];
    if (!buf || buf_bytes < (int)sizeof(stack)) {
        buf = stack;
        buf_bytes = (int)sizeof(stack);
    }
    pid_t pid = getpid();
    int capacity = buf_bytes / (int)sizeof(buf[0]);
    for (;;) {
        int bytes = proc_pidinfo(pid, PROC_PIDLISTFDS, 0, buf, buf_bytes);
        if (bytes <= 0)
            return -1;
        int count = bytes / (int)sizeof(buf[0]);
        int total = count < capacity ? bytes : proc_pidinfo(pid, PROC_PIDLISTFDS, 0, NULL, 0);
        int complete = total > 0 && total <= bytes;
        int closed = 0;
        for (int i = 0; i < count; i++) {
            int fd = buf[i].proc_fd;
            if (fd < 4)
                continue;
            int flags = fcntl(fd, F_GETFD);
            if (flags < 0 || (flags & FD_CLOEXEC))
                continue;
            if (complete) {
                if (fcntl(fd, F_SETFD, flags | FD_CLOEXEC) < 0)
                    return -1;
            } else if (close(fd) == 0) {
                closed++;
            }
        }
        if (complete)
            return 0;
        if (!closed)
            return -1;
    }
}
#endif

static int close_extra_fds(int limit
#ifdef __APPLE__
    , struct proc_fdinfo *fd_buf, int fd_buf_bytes
#endif
)
{
#if defined(__linux__) && defined(SYS_close_range)
    if (syscall(SYS_close_range, 4U, UINT_MAX, 0U) == 0)
        return 0;
#endif
#ifdef __linux__
    if (close_proc_fds() == 0)
        return 0;
#endif
#ifdef __APPLE__
    if (close_darwin_fds(fd_buf, fd_buf_bytes) == 0)
        return 0;
#endif
    // Never silently truncate the scan and pass high descriptors to exec.
    if (limit < 4 || limit > 1024 * 1024) {
        errno = ENOTSUP;
        return -1;
    }
    for (int i = 4; i < limit; i++) {
#ifdef __APPLE__
        int flags = fcntl(i, F_GETFD);
        if (flags >= 0 && !(flags & FD_CLOEXEC))
            fcntl(i, F_SETFD, flags | FD_CLOEXEC);
#else
        close(i);
#endif
    }
    return 0;
}

API int fuju_pty_available(void)
{
    int fd = open("/dev/ptmx", O_RDWR | O_NOCTTY | O_CLOEXEC);
    if (fd < 0)
        return 0;
    close(fd);
    return 1;
}

static int open_slave(int fd)
{
    char name[128];
#ifdef __APPLE__
    if (ioctl(fd, TIOCPTYGRANT) < 0 || ioctl(fd, TIOCPTYUNLK) < 0 ||
        ioctl(fd, TIOCPTYGNAME, name) < 0)
        return -1;
#else
    if (grantpt(fd) < 0 || unlockpt(fd) < 0)
        return -1;
#ifdef TIOCGPTPEER
    int peer = ioctl(fd, TIOCGPTPEER, O_RDWR | O_NOCTTY | O_CLOEXEC);
    if (peer >= 0)
        return peer;
#endif
    int error = ptsname_r(fd, name, sizeof(name));
    if (error) {
        errno = error;
        return -1;
    }
#endif
    return open(name, O_RDWR | O_NOCTTY | O_CLOEXEC);
}

static struct winsize dimensions(const PtySize *size)
{
    return (struct winsize){ .ws_row = size->rows, .ws_col = size->columns,
        .ws_xpixel = size->pixel_width, .ws_ypixel = size->pixel_height };
}

API int fuju_pty_start(const char *path, char *const argv[], char *const env[],
                  const char *cwd, const PtySize *size, int *master,
                  int *wake_read, int *wake_write, int *child)
{
    struct sigaction child_action;
    if (sigaction(SIGCHLD, NULL, &child_action) < 0)
        return errno;
    if (child_action.sa_handler == SIG_IGN || (child_action.sa_flags & SA_NOCLDWAIT))
        return ECHILD;

    int status[2], wake[2];
    int error = make_pipe(status, 0);
    if (error)
        return error;
    error = make_pipe(wake, 1);
    if (error)
        goto close_status;

    int fd = open("/dev/ptmx", O_RDWR | O_NOCTTY | O_CLOEXEC);
    if (fd < 0) {
        error = errno;
        goto close_wake;
    }
    int slave = open_slave(fd);
    struct winsize window = dimensions(size);
    if (slave < 0 || ioctl(slave, TIOCSWINSZ, &window) < 0) {
        error = errno;
        goto close_pair;
    }
    int limit = descriptor_limit();
#ifdef __APPLE__
    struct proc_fdinfo *fd_buf = NULL;
    int fd_buf_bytes = 0;
    {
        int needed = proc_pidinfo(getpid(), PROC_PIDLISTFDS, 0, NULL, 0);
        int cap = needed > 0 ? needed / (int)sizeof(*fd_buf) : 0;
        if (cap < 256)
            cap = 256;
        else if (cap < INT_MAX / 2 / (int)sizeof(*fd_buf))
            cap *= 2;
        else
            cap = INT_MAX / (int)sizeof(*fd_buf);
        fd_buf_bytes = cap * (int)sizeof(*fd_buf);
        fd_buf = malloc((size_t)fd_buf_bytes);
    }
#endif

    struct sigaction action = { .sa_handler = SIG_DFL };
    sigemptyset(&action.sa_mask);
    sigset_t blocked, previous;
    sigfillset(&blocked);
    error = pthread_sigmask(SIG_SETMASK, &blocked, &previous);
    if (error) {
#ifdef __APPLE__
        free(fd_buf);
#endif
        goto close_pair;
    }

    // forkpty hides failures in login_tty. Report each child setup failure
    // through the same CLOEXEC pipe as execve, before unblocking signals.
    pid_t pid = fork();
    if (pid == 0) {
        if (setsid() < 0 || ioctl(slave, TIOCSCTTY, 0) < 0)
            goto failed;
        for (int i = 0; i < 3; ++i) {
            if (slave == i) {
                if (fcntl(i, F_SETFD, 0) < 0)
                    goto failed;
            } else if (dup2(slave, i) < 0)
                goto failed;
        }
        for (int sig = 1; sig < NSIG; sig++)
            sigaction(sig, &action, NULL);
        sigprocmask(SIG_SETMASK, &action.sa_mask, NULL);

        // Keep only the CLOEXEC error writer above stdio. EOF on that pipe
        // tells the parent execve succeeded, even if the program exits 127.
        if (status[1] != 3) {
            if (dup2(status[1], 3) < 0 || fcntl(3, F_SETFD, FD_CLOEXEC) < 0)
                goto failed;
            status[1] = 3;
        }
#ifdef __APPLE__
        if (close_extra_fds(limit, fd_buf, fd_buf_bytes) < 0)
            goto failed;
#else
        if (close_extra_fds(limit) < 0)
            goto failed;
#endif

        if (!cwd || chdir(cwd) == 0)
            execve(path, argv, env);
failed:
        error = errno;
        while (write(status[1], &error, sizeof(error)) < 0 && errno == EINTR) {}
        _exit(127);
    }
    error = errno;
    pthread_sigmask(SIG_SETMASK, &previous, NULL);
#ifdef __APPLE__
    free(fd_buf);
#endif
    if (pid < 0)
        goto close_pair;
    close(slave);

    close(status[1]);
    int child_error;
    ssize_t count;
    do {
        count = read(status[0], &child_error, sizeof(child_error));
    } while (count < 0 && errno == EINTR);
    error = count < 0 ? errno : count == sizeof(child_error) ? child_error : EIO;
    close(status[0]);
    if (count == 0 && set_flags(fd, 1) == 0) {
        *master = fd;
        *wake_read = wake[0];
        *wake_write = wake[1];
        *child = pid;
        return 0;
    }
    if (count == 0)
        error = errno;
    close(fd);
    kill(pid, SIGKILL);
    reap(pid);
    close(wake[0]);
    close(wake[1]);
    return error;

close_pair:
    if (slave >= 0)
        close(slave);
    close(fd);
close_wake:
    close(wake[0]);
    close(wake[1]);
close_status:
    close(status[0]);
    close(status[1]);
    return error;
}

API int fuju_pty_resize(int fd, const PtySize *size)
{
    struct winsize window = dimensions(size);
    return ioctl(fd, TIOCSWINSZ, &window) < 0 ? errno : 0;
}

API PtyTransfer fuju_pty_transfer(int fd, uint8_t *data, int count, int writing, int *result)
{
    ssize_t n;
    do {
        n = writing ? write(fd, data, count) : read(fd, data, count);
    } while (n < 0 && errno == EINTR);
    if (n >= 0 || (!writing && errno == EIO)) {
        *result = n < 0 ? 0 : (int)n; // Linux reports slave hangup as EIO.
        return PTY_TRANSFER_COMPLETE;
    }
    *result = errno;
    return errno == EAGAIN || errno == EWOULDBLOCK ? PTY_TRANSFER_RETRY : PTY_TRANSFER_ERROR;
}

// Report the ready directions in result, or errno on failure.
API PtyStatus fuju_pty_poll(int fd, int wake, int interests, int *result)
{
    struct pollfd fds[2] = {
        { interests ? fd : -1, (interests & PTY_READY_READ ? POLLIN : 0) | (interests & PTY_READY_WRITE ? POLLOUT : 0), 0 },
        { wake, POLLIN, 0 }
    };
    while (poll(fds, 2, -1) < 0) {
        if (errno != EINTR) {
            *result = errno;
            return PTY_STATUS_ERROR;
        }
    }
    if ((fds[0].revents | fds[1].revents) & POLLNVAL) {
        *result = EBADF;
        return PTY_STATUS_ERROR;
    }
    if (fds[1].revents) {
        char bytes[128];
        while (read(wake, bytes, sizeof(bytes)) > 0) {}
    }
    if (fds[0].revents & (POLLERR | POLLHUP))
        *result = interests;
    else
        *result = (fds[0].revents & POLLIN ? PTY_READY_READ : 0) | (fds[0].revents & POLLOUT ? PTY_READY_WRITE : 0);
    return PTY_STATUS_COMPLETE;
}

API void fuju_pty_wake(int fd)
{
    while (write(fd, "", 1) < 0 && errno == EINTR) {}
}

// Keep the pid reserved until the parent reaps it under its lifetime lock.
// Report the exit code or 128 plus the signal in result, or errno on failure.
API PtyStatus fuju_pty_wait(int pid, int *result)
{
    siginfo_t info;
    while (waitid(P_PID, pid, &info, WEXITED | WNOWAIT) < 0) {
        if (errno != EINTR) {
            *result = errno;
            return PTY_STATUS_ERROR;
        }
    }
    *result = info.si_code == CLD_EXITED ? info.si_status : 128 + info.si_status;
    return PTY_STATUS_COMPLETE;
}

API void fuju_pty_reap(int pid)
{
    reap(pid);
}

API void fuju_pty_stop(int pid, int force)
{
    if (!force) {
        if (kill(-pid, SIGHUP) < 0)
            kill(pid, SIGHUP);
        return;
    }
    kill(-pid, SIGKILL);
    kill(pid, SIGKILL);
}

API void fuju_pty_close(int fd, int wake_read, int wake_write)
{
    close(fd);
    close(wake_read);
    close(wake_write);
}

API int fuju_pty_executable(const char *path)
{
    return access(path, X_OK) == 0;
}
