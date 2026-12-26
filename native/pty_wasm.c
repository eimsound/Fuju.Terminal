// Untrimmed .NET WebAssembly builds link every import from fuju_terminal,
// including the Unix PTY entry points. No descriptor or child can be created.
#include <errno.h>

struct winsize;

int pty_available(void) { return 0; }
int pty_executable(const char *path) { return 0; }

int pty_start(const char *path, char *const argv[], char *const env[],
              const char *cwd, struct winsize *size, int *master,
              int *wake_read, int *wake_write, int *child)
{
    return ENOSYS;
}

int pty_resize(int fd, const struct winsize *size) { __builtin_trap(); }
int pty_transfer(int fd, void *buffer, int count, int writing) { __builtin_trap(); }
int pty_poll(int fd, int wake, int interests) { __builtin_trap(); }
void pty_wake(int fd) { __builtin_trap(); }
int pty_wait(int pid) { __builtin_trap(); }
void pty_reap(int pid) { __builtin_trap(); }
void pty_stop(int pid) { __builtin_trap(); }
void pty_close(int fd, int wake_read, int wake_write) { __builtin_trap(); }
