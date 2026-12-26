// The child of a multithreaded process must not return to managed code or
// acquire locks that another thread held at fork.
#define _GNU_SOURCE
#define _DARWIN_C_SOURCE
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
#include <sys/sysctl.h>
#if __has_include(<util.h>)
#include <util.h>
#else
// Zig's Darwin headers omit util.h. libSystem provides forkpty.
#include <termios.h>
pid_t forkpty(int *, char *, struct termios *, struct winsize *);
#endif
#else
#include <dirent.h>
#include <pty.h>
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

// Keep both ends out of login_tty's way even in a GUI process with no stdio.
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

static int close_extra_fds(int limit)
{
#if defined(__linux__) && defined(SYS_close_range)
    if (syscall(SYS_close_range, 4U, UINT_MAX, 0U) == 0)
        return 0;
#endif
#ifdef __linux__
    if (close_proc_fds() == 0)
        return 0;
#endif
    // Never silently truncate the scan and pass high descriptors to exec.
    if (limit < 4 || limit > 1024 * 1024) {
        errno = ENOTSUP;
        return -1;
    }
    for (int i = 4; i < limit; i++)
        close(i);
    return 0;
}

API int pty_available(void)
{
    int fd = posix_openpt(O_RDWR | O_NOCTTY);
    if (fd < 0)
        return 0;
    close(fd);
    return 1;
}

API int pty_start(const char *path, char *const argv[], char *const env[],
                  const char *cwd, struct winsize *size, int *master,
                  int *wake_read, int *wake_write, int *child)
{
    int status[2], wake[2];
    int error = make_pipe(status, 0);
    if (error)
        return error;
    error = make_pipe(wake, 1);
    if (error)
        goto close_status;

    int limit = descriptor_limit();

    struct sigaction action = { .sa_handler = SIG_DFL };
    sigemptyset(&action.sa_mask);
    sigset_t blocked, previous;
    sigfillset(&blocked);
    error = pthread_sigmask(SIG_SETMASK, &blocked, &previous);
    if (error)
        goto close_wake;

    int fd;
    pid_t pid = forkpty(&fd, NULL, NULL, size);
    if (pid == 0) {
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
        if (close_extra_fds(limit) < 0)
            goto failed;

        if (!cwd || chdir(cwd) == 0)
            execve(path, argv, env);
failed:
        error = errno;
        while (write(status[1], &error, sizeof(error)) < 0 && errno == EINTR) {}
        _exit(127);
    }
    error = errno;
    pthread_sigmask(SIG_SETMASK, &previous, NULL);
    if (pid < 0)
        goto close_wake;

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

close_wake:
    close(wake[0]);
    close(wake[1]);
close_status:
    close(status[0]);
    close(status[1]);
    return error;
}

API int pty_resize(int fd, const struct winsize *size)
{
    return ioctl(fd, TIOCSWINSZ, size) < 0 ? errno : 0;
}

// Nonnegative byte count, -1 for would-block, otherwise -(errno + 1).
API int pty_transfer(int fd, void *buffer, int count, int writing)
{
    ssize_t n;
    do {
        n = writing ? write(fd, buffer, count) : read(fd, buffer, count);
    } while (n < 0 && errno == EINTR);
    if (n >= 0)
        return (int)n;
    if (!writing && errno == EIO) // Linux reports slave hangup as EIO.
        return 0;
    return errno == EAGAIN || errno == EWOULDBLOCK ? -1 : -errno - 1;
}

API int pty_poll(int fd, int wake, int interests)
{
    struct pollfd fds[2] = {
        { interests ? fd : -1, (interests & 1 ? POLLIN : 0) | (interests & 2 ? POLLOUT : 0), 0 },
        { wake, POLLIN, 0 }
    };
    while (poll(fds, 2, -1) < 0)
        if (errno != EINTR)
            return -errno;
    if (fds[1].revents) {
        char bytes[128];
        while (read(wake, bytes, sizeof(bytes)) > 0) {}
    }
    if (fds[0].revents & (POLLERR | POLLHUP | POLLNVAL))
        return interests;
    return (fds[0].revents & POLLIN ? 1 : 0) | (fds[0].revents & POLLOUT ? 2 : 0);
}

API void pty_wake(int fd)
{
    while (write(fd, "", 1) < 0 && errno == EINTR) {}
}

// Keep the pid reserved until the parent reaps it under its lifetime lock.
API int pty_wait(int pid)
{
    siginfo_t info;
    while (waitid(P_PID, pid, &info, WEXITED | WNOWAIT) < 0)
        if (errno != EINTR)
            return -errno;
    return info.si_code == CLD_EXITED ? info.si_status : 128 + info.si_status;
}

API void pty_reap(int pid)
{
    reap(pid);
}

API void pty_stop(int pid)
{
    kill(-pid, SIGKILL);
    kill(pid, SIGKILL);
}

API void pty_close(int fd, int wake_read, int wake_write)
{
    close(fd);
    close(wake_read);
    close(wake_write);
}

API int pty_executable(const char *path)
{
    return access(path, X_OK) == 0;
}
