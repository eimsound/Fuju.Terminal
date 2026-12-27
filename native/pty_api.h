// One declaration per entry point, shared by the Unix implementation,
// the managed binding generator and targets without a Unix PTY.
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

// The result of a call that either completes or fails with errno in its out parameter.
typedef enum {
    PTY_STATUS_COMPLETE,
    PTY_STATUS_ERROR
} PtyStatus;

#ifndef API
#define API __attribute__((visibility("default")))
#endif

#if defined(__EMSCRIPTEN__) || defined(FUJU_PTY_STUBS)
#define UNAVAILABLE { __builtin_trap(); }
#define UNSUPPORTED { return 0; }
#else
#define UNAVAILABLE ;
#define UNSUPPORTED ;
#endif

API int fuju_pty_available(void) UNSUPPORTED
API int fuju_pty_executable(const char *path) UNSUPPORTED
API int fuju_pty_start(const char *path, char *const argv[], char *const env[], const char *cwd,
                       const PtySize *size, int *master, int *wake_read, int *wake_write, int *child) UNAVAILABLE
API int fuju_pty_resize(int fd, const PtySize *size) UNAVAILABLE
API PtyTransfer fuju_pty_transfer(int fd, uint8_t *data, int count, int writing, int *result) UNAVAILABLE
API PtyStatus fuju_pty_poll(int fd, int wake, int interests, int *result) UNAVAILABLE
API void fuju_pty_wake(int fd) UNAVAILABLE
API PtyStatus fuju_pty_wait(int pid, int *result) UNAVAILABLE
API void fuju_pty_reap(int pid) UNAVAILABLE
API void fuju_pty_stop(int pid, int force) UNAVAILABLE
API void fuju_pty_close(int fd, int wake_read, int wake_write) UNAVAILABLE
