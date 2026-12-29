// The only boundary between managed code and libghostty-vt. All borrowed
// Ghostty handles stay here. Managed records use fixed-width fields.
#define GHOSTTY_STATIC
#include <ghostty/vt.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#define API __declspec(dllexport)
#else
#define API __attribute__((visibility("default")))
#endif

#if defined(__EMSCRIPTEN__) || defined(FUJU_PTY_STUBS)
#include "pty_api.h"
#endif

#ifdef __EMSCRIPTEN__
#include <malloc.h>
static void *wasm_alloc(void *ctx, size_t bytes, uint8_t log_align, uintptr_t ra) {
    if (log_align >= sizeof(size_t) * 8) return NULL;
    return memalign((size_t)1 << log_align, bytes);
}
static void wasm_free(void *ctx, void *ptr, size_t len, uint8_t log_align, uintptr_t ra) {
    free(ptr);
}
static const GhosttyAllocatorVtable wasm_vtable = {.alloc = wasm_alloc, .free = wasm_free};
const GhosttyAllocator fuju_wasm_allocator = {.vtable = &wasm_vtable};
#endif

#define TRY(expr) do { int result_ = (expr); if (result_) return result_; } while (0)
#define GET(name, ptr) ghostty_terminal_get(e->term, GHOSTTY_TERMINAL_DATA_##name, ptr)
#define SET(name, ptr) ghostty_terminal_set(e->term, GHOSTTY_TERMINAL_OPT_##name, ptr)
#define RENDER(name, ptr) ghostty_render_state_get(e->state, GHOSTTY_RENDER_STATE_DATA_##name, ptr)
#define CELL(name, ptr) ghostty_render_state_row_cells_get(e->cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_##name, ptr)

// The bridge records, events and exported signatures are the input to bindings.py.
typedef struct {
    uint32_t scalar;
    int32_t first, count;
    uint32_t foreground, background, underline_color, flags;
    GhosttyCellWide width;
    GhosttyCellSemanticContent semantic;
    uint32_t metadata;
} Cell;

// Zero in a palette field means inherited or truecolor.
enum BridgeConstants {
    SUCCESS = GHOSTTY_SUCCESS, OUT_OF_MEMORY = GHOSTTY_OUT_OF_MEMORY, INVALID_VALUE = GHOSTTY_INVALID_VALUE,
    OUT_OF_SPACE = GHOSTTY_OUT_OF_SPACE, NO_VALUE = GHOSTTY_NO_VALUE,
    PALETTE_SIZE = sizeof(((GhosttyRenderStateColors *)0)->palette) / sizeof(GhosttyColorRgb),
    PALETTE_BIAS = 1,
    INDEX_BITS = 9,
    INDEX_MASK = (1u << INDEX_BITS) - 1,
    FG_SHIFT = 1,
    LINK_MASK = (1u << FG_SHIFT) - 1,
    BG_SHIFT = FG_SHIFT + INDEX_BITS,
    UL_SHIFT = BG_SHIFT + INDEX_BITS,
    UNDERLINE_SHIFT = GHOSTTY_STYLE_UNDERLINE_SHIFT,
    UNDERLINE_MASK = GHOSTTY_STYLE_UNDERLINE_MASK,
    AREA_SELECTION = 0, AREA_SCREEN, AREA_HISTORY, AREA_HYPERLINK
};
_Static_assert(PALETTE_SIZE - 1 + PALETTE_BIAS <= INDEX_MASK && UL_SHIFT + INDEX_BITS <= 32, "Cell metadata");

typedef struct {
    int32_t y, wrap, continuation, prompt;
} Row;

typedef struct {
    uint64_t generation;
    uint32_t image_id, placement_id;
    GhosttyRenderStateKittyPlacementKind kind;
    GhosttyImageLayer layer;
    int32_t z, column, row;
    uint32_t columns, rows, offset_x, offset_y, width, height;
    uint32_t source_x, source_y, source_width, source_height, reserved;
} Placement;

typedef struct {
    uint64_t generation;
    uint32_t width, height;
    GhosttyKittyImageFormat format;
    int32_t byte_count;
} ImageInfo;

typedef struct {
    Row *rows;
    Cell *cells;
    uint32_t *scalars;
    Placement *images;
    uint64_t next_ms, generation;
    int32_t dirty, count, history, top, alternate, mouse;
    uint32_t foreground, background, cursor_color;
    int32_t x, y, visible, blink;
    GhosttyCursorStyle shape;
    int32_t tail, password, animated;
    uint32_t palette_overrides;
    int32_t foreground_override, background_override, cursor_override;
    int32_t padding;
} Frame;

_Static_assert(sizeof(Row) == 16 && sizeof(Cell) == 40 && sizeof(Placement) == 80, "Managed frame layout");
_Static_assert(sizeof(Frame) == 4 * sizeof(void *) + 104 && sizeof(ImageInfo) == 24, "Managed frame header");

typedef enum {
    EVENT_WRITEBACK, EVENT_BELL, EVENT_TITLE, EVENT_WORKING_DIRECTORY, EVENT_RENDER_HOLD, EVENT_RESET,
    EVENT_PROMPT_START, EVENT_INPUT_START, EVENT_OUTPUT_START, EVENT_COMMAND_END, EVENT_UNKNOWN_APC,
    EVENT_UNKNOWN_OSC, EVENT_CLIPBOARD_WRITE, EVENT_CLIPBOARD_READ, EVENT_NOTIFICATION, EVENT_PROGRESS,
    EVENT_RESIZE, EVENT_PROGRAM_STATUS
} EngineEvent;
_Static_assert(sizeof(EngineEvent) == 4 && sizeof(GhosttyKey) == 4 && sizeof(GhosttyKeyAction) == 4 &&
               sizeof(GhosttyMouseAction) == 4 && sizeof(GhosttyMouseButton) == 4, "Managed callback and input enums");
typedef int (*Callback)(void *, EngineEvent, int, int, const uint8_t *, size_t, const uint8_t *, size_t, void *);
typedef struct {
    GhosttyTerminal term;
    GhosttyRenderState state;
    GhosttyRenderStateRowIterator rows;
    GhosttyRenderStateRowCells cells;
    GhosttyRenderStateImageIterator images;
    GhosttyMouseEncoder mouse;
    GhosttyMouseEvent pointer;
    GhosttyKeyEncoder keyboard;
    GhosttyKeyEvent key;
    GhosttySizeReportSize size;
    Callback callback;
    void *context;
    bool held, dark;
    Frame frame;
    size_t row_cap, cell_cap, scalar_cap, image_cap, used;
} Engine;

#define EMPTY ((GhosttyString){0})
static int emit(Engine *e, EngineEvent kind, int a, int b, GhosttyString data, GhosttyString extra, void *request) {
    return e->callback(e->context, kind, a, b, data.ptr, data.len, extra.ptr, extra.len, request);
}

static void write_pty(GhosttyTerminal t, void *p, const uint8_t *bytes, size_t len) {
    emit(p, EVENT_WRITEBACK, 0, 0, (GhosttyString){.ptr = bytes, .len = len}, EMPTY, NULL);
}
static void bell(GhosttyTerminal t, void *p) { emit(p, EVENT_BELL, 0, 0, EMPTY, EMPTY, NULL); }
static void reset(GhosttyTerminal t, void *p) { emit(p, EVENT_RESET, 0, 0, EMPTY, EMPTY, NULL); }
static void title(GhosttyTerminal t, void *p) {
    GhosttyString value = {0};
    ghostty_terminal_get(t, GHOSTTY_TERMINAL_DATA_TITLE, &value);
    emit(p, EVENT_TITLE, 0, 0, value, EMPTY, NULL);
}
static void pwd(GhosttyTerminal t, void *p) {
    GhosttyString value = {0};
    ghostty_terminal_get(t, GHOSTTY_TERMINAL_DATA_PWD, &value);
    emit(p, EVENT_WORKING_DIRECTORY, 0, 0, value, EMPTY, NULL);
}
static void hold(GhosttyTerminal t, void *p, bool held) {
    ((Engine *)p)->held = held;
    emit(p, EVENT_RENDER_HOLD, held, 0, EMPTY, EMPTY, NULL);
}
extern GhosttyString fuju_terminal_semantic_aid(GhosttyTerminal);
static void semantic(GhosttyTerminal t, void *p, const GhosttyTerminalSemanticPrompt *s) {
    GhosttyString aid = fuju_terminal_semantic_aid(t);
    switch (s->kind) {
        case GHOSTTY_SEMANTIC_PROMPT_PROMPT_START: emit(p, EVENT_PROMPT_START, s->prompt_kind, 0, EMPTY, aid, NULL); break;
        case GHOSTTY_SEMANTIC_PROMPT_INPUT_START: emit(p, EVENT_INPUT_START, 0, 0, EMPTY, aid, NULL); break;
        case GHOSTTY_SEMANTIC_PROMPT_OUTPUT_START: emit(p, EVENT_OUTPUT_START, 0, 0, s->command, aid, NULL); break;
        case GHOSTTY_SEMANTIC_PROMPT_COMMAND_END: emit(p, EVENT_COMMAND_END, s->exit_code, s->has_exit_code, s->error, aid, NULL); break;
        default: break;
    }
}
static void unknown(GhosttyTerminal t, void *p, const GhosttyTerminalUnknownSequence *s) {
    if (s->tag == GHOSTTY_TERMINAL_UNKNOWN_SEQUENCE_APC)
        emit(p, EVENT_UNKNOWN_APC, s->value.apc.truncated, 0, s->value.apc.content, EMPTY, NULL);
    if (s->tag == GHOSTTY_TERMINAL_UNKNOWN_SEQUENCE_OSC)
        emit(p, EVENT_UNKNOWN_OSC, s->value.osc.truncated, s->value.osc.terminator == GHOSTTY_OSC_TERMINATOR_BEL,
             s->value.osc.content, EMPTY, NULL);
}
static void clipboard_write(GhosttyTerminal t, void *p, const GhosttyClipboardWrite *w) {
    bool allowed = false;
    if (w->contents_len <= 1) {
        GhosttyClipboardContent c = w->contents_len ? w->contents[0] : (GhosttyClipboardContent){0};
        allowed = emit(p, EVENT_CLIPBOARD_WRITE, w->location, (int)w->contents_len, c.data, c.mime, NULL);
    }
    GhosttyClipboardWriteReply reply = {.size = sizeof(reply),
        .result = allowed ? GHOSTTY_CLIPBOARD_WRITE_RESULT_SUCCESS : GHOSTTY_CLIPBOARD_WRITE_RESULT_DENIED};
    w->reply(w, &reply);
}

// Called synchronously while the managed reply bytes are pinned.
API void fuju_vt_clipboard_reply(const GhosttyClipboardRead *r, const uint8_t *data, size_t len) {
    GhosttyClipboardContent c = {.mime = r->mimes_len ? r->mimes[0] : EMPTY, .data = {.ptr = data, .len = len}};
    GhosttyClipboardReadReply reply = {.size = sizeof(reply), .result = GHOSTTY_CLIPBOARD_READ_RESULT_SUCCESS,
                                       .contents = &c, .contents_len = 1};
    r->reply(r, &reply);
}
static void clipboard_read(GhosttyTerminal t, void *p, const GhosttyClipboardRead *r) {
    if (!r->list && r->mimes_len <= 1 && emit(p, EVENT_CLIPBOARD_READ, r->location, 0,
        r->mimes_len ? r->mimes[0] : EMPTY, EMPTY, (void *)r)) return;
    GhosttyClipboardReadReply reply = {.size = sizeof(reply), .result = GHOSTTY_CLIPBOARD_READ_RESULT_DENIED};
    r->reply(r, &reply);
}
static void notification(GhosttyTerminal t, void *p, const GhosttyTerminalDesktopNotification *n) {
    emit(p, EVENT_NOTIFICATION, 0, 0, n->title, n->body, NULL);
}
static void progress(GhosttyTerminal t, void *p, const GhosttyTerminalProgressReport *r) {
    emit(p, EVENT_PROGRESS, r->state, r->progress, EMPTY, EMPTY, NULL);
}
static void program_status(GhosttyTerminal t, void *p, const GhosttyTerminalProgramStatus *r) {
    emit(p, EVENT_PROGRAM_STATUS, r->state, r->kind, r->title, r->message, NULL);
}
static void resize_window(GhosttyTerminal t, void *p, const GhosttyTerminalResizeWindow *r) {
    if (r->tag == GHOSTTY_TERMINAL_RESIZE_WINDOW_GRID)
        emit(p, EVENT_RESIZE, r->value.grid.columns, r->value.grid.rows, EMPTY, EMPTY, NULL);
}
static bool report_size(GhosttyTerminal t, void *p, GhosttySizeReportSize *size) {
    Engine *e = p;
    *size = e->size;
    GET(COLS, &size->columns);
    return true;
}
static bool scheme(GhosttyTerminal t, void *p, GhosttyColorScheme *value) {
    *value = ((Engine *)p)->dark ? GHOSTTY_COLOR_SCHEME_DARK : GHOSTTY_COLOR_SCHEME_LIGHT;
    return true;
}

API void fuju_vt_free(Engine *e) {
    if (!e) return;
    ghostty_mouse_event_free(e->pointer);
    ghostty_mouse_encoder_free(e->mouse);
    ghostty_key_event_free(e->key);
    ghostty_key_encoder_free(e->keyboard);
    ghostty_render_state_image_iterator_free(e->images);
    ghostty_render_state_row_cells_free(e->cells);
    ghostty_render_state_row_iterator_free(e->rows);
    ghostty_render_state_free(e->state);
    ghostty_terminal_free(e->term);
    free(e->frame.rows);
    free(e->frame.cells);
    free(e->frame.scalars);
    free(e->frame.images);
    free(e);
}

API int fuju_vt_resize(Engine *e, uint16_t cols, uint16_t rows, uint32_t width, uint32_t height) {
    TRY(ghostty_terminal_resize(e->term, cols, rows, width, height));
    e->size = (GhosttySizeReportSize){rows, cols, width, height};
    return ghostty_mouse_encoder_reset(e->mouse);
}
static int init(Engine *e, size_t lines, size_t bytes, uint64_t images) {
    TRY(ghostty_terminal_new(NULL, &e->term, e->size.columns, e->size.rows));
    TRY(ghostty_render_state_new(NULL, &e->state));
    TRY(ghostty_render_state_row_iterator_new(NULL, &e->rows));
    TRY(ghostty_render_state_row_cells_new(NULL, &e->cells));
    TRY(ghostty_render_state_image_iterator_new(NULL, &e->images));
    TRY(ghostty_key_encoder_new(NULL, &e->keyboard));
    TRY(ghostty_key_event_new(NULL, &e->key));
    TRY(ghostty_mouse_encoder_new(NULL, &e->mouse));
    TRY(ghostty_mouse_encoder_set(e->mouse, GHOSTTY_MOUSE_ENCODER_OPT_TRACK_LAST_CELL, &(bool){true}));
    TRY(ghostty_mouse_event_new(NULL, &e->pointer));
    TRY(SET(SCROLLBACK_MAX_BYTES, &bytes));
    TRY(SET(SCROLLBACK_MAX_LINES, &lines));
    TRY(SET(KITTY_IMAGE_STORAGE_LIMIT, &images));
    TRY(SET(USERDATA, e));
    TRY(SET(WRITE_PTY, write_pty));
    TRY(SET(BELL, bell));
    TRY(SET(TITLE_CHANGED, title));
    TRY(SET(PWD_CHANGED, pwd));
    TRY(SET(RENDER_HOLD, hold));
    TRY(SET(RESET, reset));
    TRY(SET(SEMANTIC_PROMPT, semantic));
    TRY(SET(UNKNOWN_SEQUENCE, unknown));
    size_t unknown_limit = 2048;
    TRY(SET(UNKNOWN_MAX_BYTES, &unknown_limit));
    TRY(SET(CLIPBOARD_WRITE, clipboard_write));
    TRY(SET(CLIPBOARD_READ, clipboard_read));
    TRY(SET(DESKTOP_NOTIFICATION, notification));
    TRY(SET(PROGRESS_REPORT, progress));
    TRY(SET(PROGRAM_STATUS, program_status));
    TRY(SET(RESIZE_WINDOW, resize_window));
    TRY(SET(SIZE, report_size));
    TRY(SET(COLOR_SCHEME, scheme));
    return fuju_vt_resize(e, e->size.columns, e->size.rows, e->size.cell_width, e->size.cell_height);
}

API int fuju_vt_new(Engine **out, Callback callback, void *context, uint16_t cols, uint16_t rows,
                    uint32_t width, uint32_t height, size_t lines, size_t bytes, uint64_t images) {
    *out = NULL;
    Engine *e = calloc(1, sizeof(*e));
    if (!e) return GHOSTTY_OUT_OF_MEMORY;
    e->callback = callback;
    e->context = context;
    e->size = (GhosttySizeReportSize){rows, cols, width, height};
    e->dark = true;
    int result = init(e, lines, bytes, images);
    if (result) fuju_vt_free(e);
    else *out = e;
    return result;
}
typedef struct {
    int32_t columns, history, x, y, pending_wrap, alternate;
} GridInfo;

// DECCOLM changes the column count while parsing. Every entry point that can
// change it refreshes the cached size used by rows, text areas and the mouse.
static int sync_columns(Engine *e) {
    uint16_t cols;
    TRY(GET(COLS, &cols));
    if (cols == e->size.columns) return GHOSTTY_SUCCESS;
    e->size.columns = cols;
    return ghostty_mouse_encoder_reset(e->mouse);
}

// Query the active grid without moving the viewport or consuming dirty rows.
API int fuju_vt_grid(Engine *e, GridInfo *grid) {
    uint16_t cols, x, y;
    size_t history;
    bool wrap;
    GhosttyTerminalScreen screen;
    TRY(GET(COLS, &cols));
    TRY(GET(CURSOR_X, &x));
    TRY(GET(CURSOR_Y, &y));
    TRY(GET(CURSOR_PENDING_WRAP, &wrap));
    TRY(GET(SCROLLBACK_ROWS, &history));
    TRY(GET(ACTIVE_SCREEN, &screen));
    if (history > INT32_MAX - e->size.rows) return GHOSTTY_LIMIT_EXCEEDED;
    *grid = (GridInfo){cols, (int32_t)history, x, y, wrap, screen == GHOSTTY_TERMINAL_SCREEN_ALTERNATE};
    return GHOSTTY_SUCCESS;
}

API int fuju_vt_write(Engine *e, const uint8_t *bytes, size_t len, size_t *consumed, GridInfo *grid) {
    GhosttyTerminalWriteStop stop = {.size = sizeof(stop)};
    int result = ghostty_terminal_vt_write_until(e->term, bytes, len, GHOSTTY_TERMINAL_BOUNDARY_OSC_END, &stop);
    TRY(sync_columns(e));
    if (result != GHOSTTY_SUCCESS && result != GHOSTTY_NO_VALUE) return result;
    *consumed = stop.consumed;
    return fuju_vt_grid(e, grid);
}

API int fuju_vt_track(Engine *e, uint16_t x, int32_t y, GhosttyTrackedGridRef *pin) {
    GhosttyPoint point = {.tag = GHOSTTY_POINT_TAG_SCREEN, .value = {.coordinate = {x, y}}};
    return ghostty_terminal_grid_ref_track(e->term, point, pin);
}

API int fuju_vt_locate(GhosttyTrackedGridRef pin, int32_t *x, int32_t *y) {
    GhosttyPointCoordinate point;
    if (ghostty_tracked_grid_ref_point(pin, GHOSTTY_POINT_TAG_SCREEN, &point) != GHOSTTY_SUCCESS) return false;
    *x = point.x;
    *y = point.y;
    return true;
}

API void fuju_vt_untrack(GhosttyTrackedGridRef pin) {
    ghostty_tracked_grid_ref_free(pin);
}

API int fuju_vt_pull_history(Engine *e, int enabled) {
    bool pull = enabled != 0;
    return SET(RESIZE_PULL_SCROLLBACK, &pull);
}

API int fuju_vt_reset(Engine *e) {
    ghostty_terminal_reset(e->term);
    return sync_columns(e);
}

static bool mode(Engine *e, GhosttyMode key) {
    GhosttyTerminalModeConfig m = {.mode = key};
    return GET(MODE, &m) == GHOSTTY_SUCCESS && m.value;
}
API int fuju_vt_mode(Engine *e, uint16_t number, int ansi) {
    return mode(e, ghostty_mode_new(number, ansi != 0));
}

static uint32_t rgb(GhosttyColorRgb c) {
    return 0xff000000u | (c.r << 16) | (c.g << 8) | c.b;
}
static GhosttyColorRgb unpack(uint32_t c) {
    return (GhosttyColorRgb){(uint8_t)(c >> 16), (uint8_t)(c >> 8), (uint8_t)c};
}
API int fuju_vt_colors(Engine *e, uint32_t foreground, uint32_t background, uint32_t cursor,
                       int dark, const uint32_t *palette, int count) {
    // A partial palette overrides the leading entries of the default palette.
    if (count < 0 || count > PALETTE_SIZE || (!palette && count)) return GHOSTTY_INVALID_VALUE;
    GhosttyColorRgb fg = unpack(foreground), bg = unpack(background), cur = unpack(cursor);
    e->dark = dark;
    TRY(SET(COLOR_FOREGROUND, &fg));
    TRY(SET(COLOR_BACKGROUND, &bg));
    TRY(SET(COLOR_CURSOR, cursor ? &cur : NULL));
    GhosttyColorRgb colors[PALETTE_SIZE];
    if (palette && count < PALETTE_SIZE) TRY(GET(COLOR_PALETTE_DEFAULT, colors));
    for (int i = 0; i < count; ++i) colors[i] = unpack(palette[i]);
    return SET(COLOR_PALETTE, palette ? colors : NULL);
}

// Grow only at a high-water mark. The bridge returns dense dirty rows, with
// a separate pool of UTF-32 sequences for cells with combining characters.
static void *grow(void *old, size_t *capacity, size_t count, size_t stride) {
    if (count > INT32_MAX || count > SIZE_MAX / stride) return NULL;
    size_t next = count <= SIZE_MAX / stride / 2 ? count * 2 : count;
    void *ptr = realloc(old, next * stride);
    if (ptr) *capacity = next;
    return ptr;
}
#define RESERVE(field, cap, n) do { \
    size_t needed_ = (n); \
    if (needed_ > e->cap) { \
        void *new_ = grow(e->frame.field, &e->cap, needed_, sizeof(*e->frame.field)); \
        if (!new_) return GHOSTTY_OUT_OF_MEMORY; \
        e->frame.field = new_; \
    } \
} while (0)

static inline uint32_t palette_index(GhosttyColorPaletteIndex index, int shift) {
    return ((uint32_t)index + PALETTE_BIAS) << shift;
}

static int read_cell(Engine *e, Cell *out, const GhosttyRenderStateColors *colors) {
    GhosttyCell cell;
    GhosttyCellContentTag tag;
    GhosttyCellWide width;
    GhosttyCellSemanticContent semantic_content;
    bool link, styled;
    TRY(CELL(RAW, &cell));
    TRY(ghostty_cell_get(cell, GHOSTTY_CELL_DATA_CONTENT_TAG, &tag));
    TRY(ghostty_cell_get(cell, GHOSTTY_CELL_DATA_WIDE, &width));
    TRY(ghostty_cell_get(cell, GHOSTTY_CELL_DATA_SEMANTIC_CONTENT, &semantic_content));
    TRY(ghostty_cell_get(cell, GHOSTTY_CELL_DATA_HAS_HYPERLINK, &link));
    TRY(CELL(HAS_STYLING, &styled));
    *out = (Cell){.width = width, .semantic = semantic_content, .metadata = link ? LINK_MASK : 0,
                  .first = (int32_t)e->used};
    if (tag == GHOSTTY_CELL_CONTENT_CODEPOINT || tag == GHOSTTY_CELL_CONTENT_CODEPOINT_GRAPHEME)
        TRY(ghostty_cell_get(cell, GHOSTTY_CELL_DATA_CODEPOINT, &out->scalar));
    if (tag == GHOSTTY_CELL_CONTENT_CODEPOINT_GRAPHEME) {
        uint32_t local[16];
        GhosttyCodepointBuffer buf = {.ptr = local, .cap = 16};
        int result = CELL(GRAPHEMES_BUF, &buf);
        if (result && result != GHOSTTY_OUT_OF_SPACE) return result;
        if (buf.len > INT32_MAX - e->used) return GHOSTTY_LIMIT_EXCEEDED;
        RESERVE(scalars, scalar_cap, e->used + buf.len);
        if (result == GHOSTTY_OUT_OF_SPACE) {
            buf.ptr = e->frame.scalars + e->used;
            buf.cap = buf.len;
            TRY(CELL(GRAPHEMES_BUF, &buf));
        } else if (buf.len) {
            memcpy(e->frame.scalars + e->used, local, buf.len * sizeof(uint32_t));
        }
        e->used += buf.len;
        out->count = (int32_t)buf.len;
    }
    if (styled) {
        GhosttyStyle style;
        TRY(CELL(STYLE, &style));
        out->flags = style.flags;
        if (style.fg_color.tag == GHOSTTY_STYLE_COLOR_PALETTE)
            out->metadata |= palette_index(style.fg_color.value.palette, FG_SHIFT);
        if ((tag == GHOSTTY_CELL_CONTENT_CODEPOINT || tag == GHOSTTY_CELL_CONTENT_CODEPOINT_GRAPHEME) &&
            style.bg_color.tag == GHOSTTY_STYLE_COLOR_PALETTE)
            out->metadata |= palette_index(style.bg_color.value.palette, BG_SHIFT);
        GhosttyStyleColor ul = style.underline_color;
        if (ul.tag == GHOSTTY_STYLE_COLOR_RGB) out->underline_color = rgb(ul.value.rgb);
        if (ul.tag == GHOSTTY_STYLE_COLOR_PALETTE) {
            out->metadata |= palette_index(ul.value.palette, UL_SHIFT);
            out->underline_color = rgb(colors->palette[ul.value.palette]);
        }
        GhosttyColorRgb fg;
        if (CELL(FG_COLOR, &fg) == GHOSTTY_SUCCESS) out->foreground = rgb(fg);
    }
    if (tag == GHOSTTY_CELL_CONTENT_BG_COLOR_PALETTE) {
        GhosttyColorPaletteIndex index;
        TRY(ghostty_cell_get(cell, GHOSTTY_CELL_DATA_COLOR_PALETTE, &index));
        out->metadata |= palette_index(index, BG_SHIFT);
        out->background = rgb(colors->palette[index]);
    } else if (styled || tag == GHOSTTY_CELL_CONTENT_BG_COLOR_RGB) {
        GhosttyColorRgb bg;
        if (CELL(BG_COLOR, &bg) == GHOSTTY_SUCCESS) out->background = rgb(bg);
    }
    return GHOSTTY_SUCCESS;
}

static int read_row(Engine *e, uint16_t y, const GhosttyRenderStateColors *colors) {
    Frame *f = &e->frame;
    size_t cols = e->size.columns;
    RESERVE(rows, row_cap, f->dirty + 1);
    if ((size_t)f->dirty >= INT32_MAX / cols) return GHOSTTY_LIMIT_EXCEEDED;
    RESERVE(cells, cell_cap, (f->dirty + 1) * cols);
    Row *row = &f->rows[f->dirty];
    GhosttyRow raw;
    bool wrap, continuation;
    GhosttyRowSemanticPrompt prompt;
    TRY(ghostty_render_state_row_get(e->rows, GHOSTTY_RENDER_STATE_ROW_DATA_RAW, &raw));
    TRY(ghostty_row_get(raw, GHOSTTY_ROW_DATA_WRAP, &wrap));
    TRY(ghostty_row_get(raw, GHOSTTY_ROW_DATA_WRAP_CONTINUATION, &continuation));
    TRY(ghostty_row_get(raw, GHOSTTY_ROW_DATA_SEMANTIC_PROMPT, &prompt));
    *row = (Row){y, wrap, continuation, prompt};
    TRY(ghostty_render_state_row_get(e->rows, GHOSTTY_RENDER_STATE_ROW_DATA_CELLS, &e->cells));
    Cell *cells = f->cells + cols * f->dirty++;
    for (size_t x = 0; x < cols; ++x) {
        if (!ghostty_render_state_row_cells_next(e->cells)) return GHOSTTY_INVALID_VALUE;
        TRY(read_cell(e, cells + x, colors));
    }
    return GHOSTTY_SUCCESS;
}

static int read_images(Engine *e) {
    Frame *f = &e->frame;
    TRY(RENDER(IMAGE_PLACEMENTS_GENERATION, &f->generation));
    TRY(RENDER(IMAGE_ITERATOR, &e->images));
    f->count = 0;
    while (ghostty_render_state_image_iterator_next(e->images)) {
        RESERVE(images, image_cap, (size_t)f->count + 1);
        Placement *p = f->images + f->count++;
        *p = (Placement){0};
#define IMAGE(name, field) TRY(ghostty_render_state_image_get(e->images, GHOSTTY_RENDER_STATE_IMAGE_DATA_##name, &p->field))
        IMAGE(IMAGE_GENERATION, generation);
        IMAGE(IMAGE_ID, image_id);
        IMAGE(KITTY_PLACEMENT_ID, placement_id);
        IMAGE(KITTY_KIND, kind);
        IMAGE(LAYER, layer);
        IMAGE(Z, z);
        IMAGE(VIEWPORT_COL, column);
        IMAGE(VIEWPORT_ROW, row);
        IMAGE(GRID_COLS, columns);
        IMAGE(GRID_ROWS, rows);
        IMAGE(CELL_OFFSET_X, offset_x);
        IMAGE(CELL_OFFSET_Y, offset_y);
        IMAGE(PIXEL_WIDTH, width);
        IMAGE(PIXEL_HEIGHT, height);
        IMAGE(SOURCE_X, source_x);
        IMAGE(SOURCE_Y, source_y);
        IMAGE(SOURCE_WIDTH, source_width);
        IMAGE(SOURCE_HEIGHT, source_height);
#undef IMAGE
    }
    return GHOSTTY_SUCCESS;
}

extern uint32_t fuju_terminal_color_overrides(GhosttyTerminal, bool *, bool *, bool *);

API int fuju_vt_capture(Engine *e, int32_t offset, uint64_t now, int full, int force, Frame **out) {
    *out = NULL;
    if (offset < 0) return GHOSTTY_INVALID_VALUE;
    if (e->held && !force) return GHOSTTY_SUCCESS;
    Frame *f = &e->frame;
    GhosttyTerminalScrollbar scroll;
    GhosttyTerminalScreen screen;
    bool mouse;
    TRY(GET(SCROLLBAR, &scroll));
    TRY(GET(ACTIVE_SCREEN, &screen));
    TRY(GET(MOUSE_TRACKING, &mouse));
    f->alternate = screen == GHOSTTY_TERMINAL_SCREEN_ALTERNATE;
    f->mouse = mouse;
    if (scroll.total < scroll.len || scroll.total - scroll.len > INT32_MAX) return GHOSTTY_LIMIT_EXCEEDED;
    f->history = (int32_t)(scroll.total - scroll.len);
    f->top = offset >= f->history ? 0 : f->history - offset;
    if (scroll.offset != (uint64_t)f->top) {
        GhosttyTerminalScrollViewport pos = {.tag = offset ? GHOSTTY_TERMINAL_SCROLL_VIEWPORT_ROW :
            GHOSTTY_TERMINAL_SCROLL_VIEWPORT_BOTTOM, .value = {.row = f->top}};
        TRY(ghostty_terminal_scroll_viewport(e->term, pos));
    }
    GhosttyKittyGraphics graphics;
    TRY(GET(KITTY_GRAPHICS, &graphics));
    int tick = ghostty_kitty_graphics_animation_tick(graphics, now, &f->next_ms);
    f->animated = tick == GHOSTTY_SUCCESS;
    if (!f->animated && tick != GHOSTTY_NO_VALUE) return tick;
    bool fg, bg, cur;
    uint32_t overrides = fuju_terminal_color_overrides(e->term, &fg, &bg, &cur);
    full |= overrides != f->palette_overrides || fg != f->foreground_override || bg != f->background_override;
    TRY(ghostty_render_state_update(e->state, e->term));
    GhosttyRenderStateColors colors = {.size = sizeof(colors)};
    GhosttyRenderStateCursor cursor = {.size = sizeof(cursor)};
    TRY(RENDER(COLORS, &colors));
    TRY(RENDER(CURSOR, &cursor));
    f->foreground = rgb(colors.foreground);
    f->background = rgb(colors.background);
    f->cursor_color = colors.cursor_has_value ? rgb(colors.cursor) : 0;
    f->x = cursor.viewport_x;
    f->y = cursor.viewport_y;
    f->visible = cursor.visible && cursor.viewport_has_value;
    f->blink = cursor.blinking;
    f->shape = cursor.visual_style;
    f->tail = cursor.wide_tail;
    f->password = cursor.password_input;
    TRY(RENDER(ROW_ITERATOR, &e->rows));
    e->used = f->dirty = 0;
    uint16_t y = 0;
    if (full) {
        while (ghostty_render_state_row_iterator_next(e->rows)) TRY(read_row(e, y++, &colors));
    } else {
        while (ghostty_render_state_row_iterator_next_dirty(e->rows, &y)) TRY(read_row(e, y, &colors));
    }
    TRY(read_images(e));
    TRY(ghostty_render_state_clean(e->state));
    f->palette_overrides = overrides;
    f->foreground_override = fg;
    f->background_override = bg;
    f->cursor_override = cur;
    *out = f;
    return GHOSTTY_SUCCESS;
}

API int fuju_vt_pixels(Engine *e, uint32_t id, uint64_t generation, ImageInfo *info, uint8_t *buf, size_t cap) {
    GhosttyKittyGraphics graphics;
    TRY(GET(KITTY_GRAPHICS, &graphics));
    GhosttyKittyGraphicsImage image = ghostty_kitty_graphics_image(graphics, id);
    if (!image) return GHOSTTY_NO_VALUE;
#define READ(name, ptr) TRY(ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_##name, ptr))
    READ(GENERATION, &info->generation);
    if (generation != info->generation) return GHOSTTY_NO_VALUE;
    READ(WIDTH, &info->width);
    READ(HEIGHT, &info->height);
    READ(FORMAT, &info->format);
    GhosttyString pixels;
    READ(PIXELS, &pixels);
#undef READ
    if (pixels.len > INT32_MAX) return GHOSTTY_LIMIT_EXCEEDED;
    info->byte_count = (int32_t)pixels.len;
    if (cap < pixels.len) return GHOSTTY_OUT_OF_SPACE;
    if (pixels.len) memcpy(buf, pixels.ptr, pixels.len);
    return GHOSTTY_SUCCESS;
}

static int grid(Engine *e, uint16_t x, uint32_t y, GhosttyGridRef *ref) {
    GhosttyPoint point = {.tag = GHOSTTY_POINT_TAG_SCREEN, .value = {.coordinate = {x, y}}};
    return ghostty_terminal_grid_ref(e->term, point, ref);
}
API int fuju_vt_hyperlink(Engine *e, uint16_t x, int32_t y, uint8_t *buf, size_t cap, size_t *len) {
    GhosttyGridRef ref;
    // A viewer can still be displaying a frame from before a resize or history prune.
    int result = grid(e, x, y, &ref);
    if (result == GHOSTTY_INVALID_VALUE) return GHOSTTY_NO_VALUE;
    if (result) return result;
    return ghostty_grid_ref_hyperlink_uri(&ref, buf, cap, len);
}
API int fuju_vt_text(Engine *e, int area, uint16_t x, int32_t y, uint16_t x2, int32_t y2,
                     int rect, int unwrap, uint8_t *buf, size_t cap, size_t *len) {
    if (area != AREA_SELECTION) {
        if (area != AREA_SCREEN && area != AREA_HISTORY) return GHOSTTY_INVALID_VALUE;
        size_t history;
        TRY(GET(SCROLLBACK_ROWS, &history));
        if (history > INT32_MAX - e->size.rows) return GHOSTTY_LIMIT_EXCEEDED;
        x = 0;
        x2 = e->size.columns - 1;
        y = area == AREA_SCREEN ? (int32_t)history : 0;
        y2 = (int32_t)(history + e->size.rows - 1);
    }
    GhosttySelection s = {.rectangle = rect != 0};
    TRY(grid(e, x, y, &s.start));
    TRY(grid(e, x2, y2, &s.end));
    GhosttyFormatter fmt;
    TRY(ghostty_formatter_terminal_new(NULL, &fmt, e->term));
    bool trim = true, join = unwrap;
    int r = ghostty_formatter_set(fmt, GHOSTTY_FORMATTER_OPT_SELECTION, &s);
    if (!r) r = ghostty_formatter_set(fmt, GHOSTTY_FORMATTER_OPT_TRIM, &trim);
    if (!r) r = ghostty_formatter_set(fmt, GHOSTTY_FORMATTER_OPT_UNWRAP, &join);
    if (!r) r = ghostty_formatter_format_buf(fmt, buf, cap, len);
    ghostty_formatter_free(fmt);
    return r;
}

API int fuju_vt_key(Engine *e, GhosttyKey key, GhosttyKeyAction action, GhosttyMods mods,
                    GhosttyMods consumed, uint32_t unshifted,
                    int composing, int option_as_alt, const uint8_t *text, size_t size,
                    uint8_t *buf, size_t cap, size_t *len) {
    TRY(ghostty_key_encoder_set_from_terminal(e->keyboard, e->term));
    GhosttyOptionAsAlt option = option_as_alt ? GHOSTTY_OPTION_AS_ALT_TRUE : GHOSTTY_OPTION_AS_ALT_FALSE;
    TRY(ghostty_key_encoder_set(e->keyboard, GHOSTTY_KEY_ENCODER_OPT_MACOS_OPTION_AS_ALT, &option));
    TRY(ghostty_key_event_set_key(e->key, key));
    TRY(ghostty_key_event_set_action(e->key, action));
    TRY(ghostty_key_event_set_mods(e->key, mods));
    TRY(ghostty_key_event_set_consumed_mods(e->key, consumed));
    TRY(ghostty_key_event_set_unshifted_codepoint(e->key, unshifted));
    TRY(ghostty_key_event_set_composing(e->key, composing));
    TRY(ghostty_key_event_set_utf8(e->key, (GhosttyString){.ptr = text, .len = size}));
    int result = ghostty_key_encoder_encode(e->keyboard, e->key, buf, cap, len);
    ghostty_key_event_set_utf8(e->key, EMPTY);
    return result;
}
API int fuju_vt_mouse(Engine *e, GhosttyMouseAction action, GhosttyMouseButton button, GhosttyMods mods,
                      float x, float y, int pressed,
                      uint8_t *buf, size_t cap, size_t *len) {
    uint64_t width = (uint64_t)e->size.columns * e->size.cell_width;
    uint64_t height = (uint64_t)e->size.rows * e->size.cell_height;
    GhosttyMouseEncoderSize size = {.size = sizeof(size),
        .screen_width = width > UINT32_MAX ? UINT32_MAX : (uint32_t)width,
        .screen_height = height > UINT32_MAX ? UINT32_MAX : (uint32_t)height,
        .cell_width = e->size.cell_width, .cell_height = e->size.cell_height};
    bool down = pressed;
    TRY(ghostty_mouse_encoder_set_from_terminal(e->mouse, e->term));
    TRY(ghostty_mouse_encoder_set(e->mouse, GHOSTTY_MOUSE_ENCODER_OPT_SIZE, &size));
    TRY(ghostty_mouse_encoder_set(e->mouse, GHOSTTY_MOUSE_ENCODER_OPT_ANY_BUTTON_PRESSED, &down));
    TRY(ghostty_mouse_event_set_action(e->pointer, action));
    if (button != GHOSTTY_MOUSE_BUTTON_UNKNOWN) TRY(ghostty_mouse_event_set_button(e->pointer, button));
    else TRY(ghostty_mouse_event_clear_button(e->pointer));
    TRY(ghostty_mouse_event_set_mods(e->pointer, mods));
    TRY(ghostty_mouse_event_set_position(e->pointer, (GhosttyMousePosition){x, y}));
    return ghostty_mouse_encoder_encode(e->mouse, e->pointer, buf, cap, len);
}
API int fuju_vt_focus(Engine *e, int focus, uint8_t *buf, size_t cap, size_t *len) {
    *len = 0;
    if (!mode(e, GHOSTTY_MODE_FOCUS_EVENT)) return GHOSTTY_SUCCESS;
    return ghostty_focus_encode(focus ? GHOSTTY_FOCUS_GAINED : GHOSTTY_FOCUS_LOST, buf, cap, len);
}
API int fuju_vt_paste(Engine *e, char *text, size_t size, uint8_t *buf, size_t cap, size_t *len) {
    return ghostty_paste_encode(text, size, mode(e, GHOSTTY_MODE_BRACKETED_PASTE), buf, cap, len);
}
API int fuju_vt_safe(const char *text, size_t len) { return ghostty_paste_is_safe(text, len); }
