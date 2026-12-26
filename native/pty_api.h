// One declaration per entry point, shared by the Unix implementation,
// the managed binding generator and the untrimmed WebAssembly import table.
#include <stdint.h>

typedef struct {
    uint16_t columns, rows, pixel_width, pixel_height;
} PtySize;

typedef enum {
    PTY_READY_READ = 1,
    PTY_READY_WRITE = 2
} PtyReady;

typedef enum {
    PTY_TRANSFER_COMPLETE,
    PTY_TRANSFER_RETRY,
    PTY_TRANSFER_ERROR
} PtyTransfer;

#ifdef __EMSCRIPTEN__
#define UNAVAILABLE { __builtin_trap(); }
#define UNSUPPORTED { return 0; }
#else
#define UNAVAILABLE ;
#define UNSUPPORTED ;
#endif

int fuju_pty_available(void) UNSUPPORTED
int fuju_pty_executable(const char *path) UNSUPPORTED
int fuju_pty_start(const char *path, char *const argv[], char *const env[], const char *cwd,
                   const PtySize *size, int *master, int *wake_read, int *wake_write, int *child) UNAVAILABLE
int fuju_pty_resize(int fd, const PtySize *size) UNAVAILABLE
PtyTransfer fuju_pty_transfer(int fd, uint8_t *data, int count, int writing, int *result) UNAVAILABLE
int fuju_pty_poll(int fd, int wake, int interests) UNAVAILABLE
void fuju_pty_wake(int fd) UNAVAILABLE
int fuju_pty_wait(int pid) UNAVAILABLE
void fuju_pty_reap(int pid) UNAVAILABLE
void fuju_pty_stop(int pid, int force) UNAVAILABLE
void fuju_pty_close(int fd, int wake_read, int wake_write) UNAVAILABLE
