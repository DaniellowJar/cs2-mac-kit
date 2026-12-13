// Win32 compatibility shim for the macOS player.
//
// Mono's dllmap routes kernel32/user32 to something, but the specific
// entry points the game reaches are not in macOS libSystem:
//   GetFullPathName -> Windows-only (macOS uses realpath/_NSGetExecutablePath)
//   FindWindow      -> Windows-only
//
// So we implement the ones that actually execute on the game path, and
// return benign values for the rest. Mono passes UTF-16 strings and uses
// 32-bit lengths throughout.
//
// Reach so far, from Player.log:
//   System.IO.NativeMethods.GetFullPathName
//     <- System.IO.LongPath.NormalizeLongPath
//     <- Game.SceneFlow.GameManager.ParseOptions
//   Game.SceneFlow.GameManager.FindWindow
//     <- Game.SceneFlow.GameManager.SetWindowsTitle

#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <errno.h>
#include <limits.h>
#include <unistd.h>
#include <time.h>
#include <sys/stat.h>
#include <fcntl.h>
#include <sys/fcntl.h>   /* F_GETPATH */
#include <dirent.h>      /* opendir/readdir for FindFirstFile */
#include <sys/types.h>

// --- kernel32 -------------------------------------------------------------

static void rea_from_utf16(const uint16_t* in, char* out, size_t outBytes);

#include <pthread.h>
// realpath() costs a getattrlist + statfs per call, and the game normalises every asset path before each open/exists
// (texture streaming does thousands per second at High). On the fskit exFAT volume that holds Content that was ~70% of the
// main thread. Resolve each directory once and append the file name: same result as realpath for a plain file name in an
// existing directory (exFAT has no symlinks; symlinked directories such as Data/Content are resolved by the directory
// realpath). Not cached: relative paths, names "." / "..", paths ending in '/', directories that do not resolve.
// CS2_SHIM_NO_PATHCACHE=1 restores the old behaviour.
#define REA_PC_SLOTS 8192
static struct { uint64_t h; char *dir, *res; } rea_pc[REA_PC_SLOTS];
static pthread_mutex_t rea_pc_mu = PTHREAD_MUTEX_INITIALIZER;
static int rea_pc_off = -1;
static int rea_cached_fullpath(const char *in, char *out, size_t outBytes)
{
    if (rea_pc_off < 0) rea_pc_off = getenv("CS2_SHIM_NO_PATHCACHE") != NULL;
    if (rea_pc_off || in[0] != '/') return 0;
    const char *slash = strrchr(in, '/');
    const char *base = slash + 1;
    if (!*base || !strcmp(base, ".") || !strcmp(base, "..")) return 0;
    size_t dlen = (size_t)(slash - in);
    if (dlen == 0 || dlen >= PATH_MAX * 4) return 0;
    uint64_t h = 1469598103934665603ull;
    for (size_t i = 0; i < dlen; i++) { h ^= (uint8_t)in[i]; h *= 1099511628211ull; }
    size_t slot = (size_t)(h % REA_PC_SLOTS);
    char res[PATH_MAX * 4]; int hit = 0;
    pthread_mutex_lock(&rea_pc_mu);
    if (rea_pc[slot].dir && rea_pc[slot].h == h && strlen(rea_pc[slot].dir) == dlen && !memcmp(rea_pc[slot].dir, in, dlen)) {
        strncpy(res, rea_pc[slot].res, sizeof(res) - 1); res[sizeof(res) - 1] = 0; hit = 1;
    }
    pthread_mutex_unlock(&rea_pc_mu);
    if (!hit) {
        char dir[PATH_MAX * 4]; memcpy(dir, in, dlen); dir[dlen] = 0;
        if (realpath(dir, res) == NULL) return 0;
        struct stat st; if (stat(res, &st) != 0 || !S_ISDIR(st.st_mode)) return 0;
        char *d = strdup(dir), *r = strdup(res);
        if (!d || !r) { free(d); free(r); return 0; }
        pthread_mutex_lock(&rea_pc_mu);
        char *od = rea_pc[slot].dir, *orr = rea_pc[slot].res;
        rea_pc[slot].h = h; rea_pc[slot].dir = d; rea_pc[slot].res = r;
        pthread_mutex_unlock(&rea_pc_mu);
        // Old strings are freed: readers copy under the lock, so nothing else holds them.
        free(od); free(orr);
    }
        int n = snprintf(out, outBytes, "%s%s%s", res, (res[0] == '/' && res[1] == 0) ? "" : "/", base);
    if (n < 0 || (size_t)n >= outBytes) return 0;
    struct stat ls;
    // Missing files and symlinked names go the old way (realpath fails -> unresolved lexical path), so results stay identical.
    if (lstat(out, &ls) != 0 || S_ISLNK(ls.st_mode)) return 0;
    return 1;
}

// Mono wants the absolute path. realpath() resolves symlinks too, which
// matches Win32 semantics closely enough for path normalisation.
uint32_t GetFullPathName(const uint16_t* name, uint32_t bufLen,
                         uint16_t* buf, void* filePart)
{
    (void)filePart;
    if (!name || !buf) return 0;

    char in[PATH_MAX * 4];
    char out[PATH_MAX * 4];

    // UTF-16 -> UTF-8, also strips any \\?\ prefix and folds backslashes.
    rea_from_utf16(name, in, sizeof(in));

    if (rea_cached_fullpath(in, out, sizeof(out))) {
        // resolved through the directory cache
    } else if (realpath(in, out) == NULL) {
        // Path may not exist yet; fall back to a lexical absolute join so
        // the caller still gets something sane rather than 0.
        if (in[0] == '/') {
            strncpy(out, in, sizeof(out) - 1);
            out[sizeof(out) - 1] = '\0';
        } else {
            char cwd[PATH_MAX];
            if (getcwd(cwd, sizeof(cwd)) == NULL) return 0;
            snprintf(out, sizeof(out), "%s/%s", cwd, in);
        }
    }

    // UTF-8 -> UTF-16 into the caller's buffer
    size_t m = strlen(out);
    if (m + 1 > bufLen / sizeof(uint16_t)) {
        // Buffer too small: return the required length including NUL, as Win32 does.
        return (uint32_t)((m + 1) * sizeof(uint16_t));
    }
    for (size_t i = 0; i <= m; i++) buf[i] = (uint16_t)(uint8_t)out[i];
    return (uint32_t)((m + 1) * sizeof(uint16_t));
}

uint32_t GetShortPathName(const uint16_t*, uint16_t*, uint32_t) { return 0; }
uint32_t GetLongPathName(const uint16_t*, uint16_t*, uint32_t) { return 0; }

uint32_t GetModuleFileName(void* hModule, uint16_t* buf, uint32_t bufLen)
{
    if (!buf || bufLen == 0) return 0;
    char exe[PATH_MAX];
    ssize_t n = readlink("/proc/self/exe", exe, sizeof(exe) - 1);
    if (n <= 0) {
        if (getcwd(exe, sizeof(exe)) == NULL) return 0;
        n = (ssize_t)strlen(exe);
    }
    exe[n] = '\0';
    size_t m = strlen(exe);
    if (m + 1 > bufLen / 2) return (uint32_t)((m + 1) * 2);
    for (size_t i = 0; i <= m; i++) buf[i] = (uint16_t)(uint8_t)exe[i];
    return (uint32_t)((m + 1) * 2);
}

// --- user32 ---------------------------------------------------------------

// No HWND on macOS. Returning NULL is the honest answer: SetWindowsTitle
// uses the result only to find an existing window, and Unity owns ours.
void* FindWindowA(const char*, const char*) { return NULL; }
void* FindWindowW(const uint16_t*, const uint16_t*) { return NULL; }
void* FindWindowExA(void*, void*, const char*, const char*) { return NULL; }
void* FindWindowExW(void*, void*, const uint16_t*, const uint16_t*) { return NULL; }

int MessageBoxA(void*, const char*, const char*, uint32_t) { return 1; }
int MessageBoxW(void*, const uint16_t*, const uint16_t*, uint32_t) { return 1; }

// --- advapi32 / shell32 ----------------------------------------------------

// Registry access is Windows-only. CS2 uses this for Steam/launcher
// integration; returning "not found" is the correct degraded behaviour.
int32_t RegOpenKeyExW(void*, const uint16_t*, uint32_t, uint32_t, void**) { return 2; } // ERROR_FILE_NOT_FOUND
int32_t RegQueryValueExW(void*, const uint16_t*, void*, uint32_t, void*, void*) { return 2; }

void* CommandLineToArgvW(const uint16_t*, int32_t*) { return NULL; }

// --- next tier: surfaced one at a time by running the game ----------------

// Unity/Mono sets this to suppress Win32 dialogs. Nothing to suppress here.
uint32_t SetThreadErrorMode(uint32_t mode, uint32_t* previous)
{
    if (previous) *previous = 0;
    return mode;
}

int32_t SetThreadUILanguage(uint32_t lang) { return 1; }
uint32_t GetThreadUILanguage(void) { return 0; }

// Process/thread identity.
uint32_t GetCurrentProcessId(void) { return (uint32_t)getpid(); }
uint32_t GetCurrentThreadId(void) { return 1; }
void* GetCurrentProcess(void) { return (void*)(intptr_t)getpid(); }
void* GetCurrentThread(void) { return (void*)(intptr_t)1; }

// Timing. Return a monotonically increasing millisecond counter; Mono uses
// this for Stopwatch, so it must actually advance or the game will spin.
uint64_t GetTickCount64(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000u + (uint64_t)(ts.tv_nsec / 1000000);
}
uint32_t GetTickCount(void) { return (uint32_t)GetTickCount64(); }

int32_t QueryPerformanceCounter(int64_t* counter)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    if (counter)
        *counter = (int64_t)ts.tv_sec * 1000000000LL + ts.tv_nsec;
    return 1;
}
int32_t QueryPerformanceFrequency(int64_t* freq)
{
    if (freq) *freq = 1000000000LL;
    return 1;
}

__attribute__((constructor))
static void shim_init(void) {
    FILE* f = fopen("/tmp/shim_loaded.txt", "w");
    if (f) { fprintf(f, "shim loaded\n"); fclose(f); }
}

// Win32 error state. This was `uint32_t GetLastError(void) { return 0; }`, which
// is why every file failure in the game reported error code 0 and the resulting
// Mono Win32Exception had no message to show.
static _Thread_local uint32_t rea_last_error = 0;

uint32_t GetLastError(void) {
    fprintf(stderr, "[shim] GetLastError -> %u\n", rea_last_error);
    fflush(stderr);
    return rea_last_error;
}
void SetLastError(uint32_t code) { rea_last_error = code; }

// Map the handful of errno values that actually surface here onto Win32 codes,
// so Mono's Win32Exception carries something meaningful.
static uint32_t rea_win32_from_errno(int e)
{
    switch (e) {
    case ENOENT:        return 2;    /* ERROR_FILE_NOT_FOUND */
    case EACCES:        return 5;    /* ERROR_ACCESS_DENIED */
    case EEXIST:        return 183;  /* ERROR_ALREADY_EXISTS */
    case ENOTDIR:       return 267;  /* ERROR_DIRECTORY */
    case ENAMETOOLONG:  return 206;  /* ERROR_FILENAME_EXCED_RANGE */
    case ENOSPC:        return 112;  /* ERROR_DISK_FULL */
    case EROFS:         return 19;   /* ERROR_WRITE_PROTECT */
    case EPERM:         return 5;
    case EMFILE:
    case ENFILE:        return 4;    /* ERROR_TOO_MANY_OPEN_FILES */
    default:            return 1;    /* ERROR_INVALID_FUNCTION */
    }
}

static void rea_set_errno(int e) { rea_last_error = rea_win32_from_errno(e); }

// FormatMessage is called by Mono's BCL whenever it turns a failed Win32 call
// into a message. Without it the process throws EntryPointNotFoundException
// *instead of* the real error, which hid the failure entirely:
//
//   EntryPointNotFoundException: FormatMessage ...
//     at System.IO.Helper.GetMessageFromErrorCode
//     at System.IO.LongDirectory.CreateDirectory
//     at Colossal.IO.IOUtils.EnsureDirectory
//
// Windows reads these from a message-table resource, which does not exist on
// macOS. Return a description built from GetLastError().
uint32_t FormatMessageW(uint32_t flags, void* source, uint32_t msgId,
                        uint32_t langId, uint16_t* buf, uint32_t bufLen,
                        void* args)
{
    (void)flags; (void)source; (void)langId; (void)args;
    if (!buf || bufLen == 0) return 0;

    uint32_t code = msgId ? msgId : rea_last_error;
    char msg[256];
    int n;
    switch (code) {
    case 2:   n = snprintf(msg, sizeof(msg), "The system cannot find the file specified."); break;
    case 3:   n = snprintf(msg, sizeof(msg), "The system cannot find the path specified."); break;
    case 5:   n = snprintf(msg, sizeof(msg), "Access is denied."); break;
    case 19:  n = snprintf(msg, sizeof(msg), "The media is write protected."); break;
    case 112: n = snprintf(msg, sizeof(msg), "There is not enough space on the disk."); break;
    case 183: n = snprintf(msg, sizeof(msg), "An attempt was made to create a file that already exists."); break;
    case 206: n = snprintf(msg, sizeof(msg), "The filename or extension is too long."); break;
    case 267: n = snprintf(msg, sizeof(msg), "The directory name is invalid."); break;
    default:  n = snprintf(msg, sizeof(msg), "Windows error %u.", code); break;
    }
    if (n < 0) n = 0;

    size_t chars = (size_t)n < bufLen - 1 ? (size_t)n : (size_t)bufLen - 1;
    for (size_t i = 0; i < chars; i++) buf[i] = (uint16_t)(uint8_t)msg[i];
    buf[chars] = 0;
    return (uint32_t)n;
}

uint32_t FormatMessageA(uint32_t flags, void* source, uint32_t msgId,
                        uint32_t langId, char* buf, uint32_t bufLen, void* args)
{
    if (!buf || bufLen == 0) return 0;
    uint16_t wide[256];
    uint32_t n = FormatMessageW(flags, source, msgId, langId, wide, 256, args);
    size_t copy = n < bufLen ? n : bufLen - 1;
    for (size_t i = 0; i < copy; i++) buf[i] = (char)wide[i];
    buf[copy] = '\0';
    return n;
}

uint32_t FormatMessage(uint32_t flags, void* source, uint32_t msgId,
                       uint32_t langId, char* buf, uint32_t bufLen, void* args)
{
    return FormatMessageA(flags, source, msgId, langId, buf, bufLen, args);
}
void SetUnhandledExceptionFilter(void*) {}

uint32_t WaitForSingleObject(void*, uint32_t) { return 0; }
int32_t SleepEx(uint32_t ms, int32_t alertable) { usleep(ms * 1000); return 0; }
void Sleep(uint32_t ms) { usleep(ms * 1000); }

// Environment.
int32_t SetEnvironmentVariableW(const uint16_t*, const uint16_t*) { return 1; }

// Locale-ish, used by string formatting paths.
int32_t GetLocaleInfoW(uint32_t, uint32_t, uint16_t*, int32_t) { return 0; }
int32_t GetUserDefaultLCID(void) { return 0; }

// --- file API --------------------------------------------------------------
// Mono's System.IO is built on these, and Colossal's asset database reads
// .cok files through it, so these are load-bearing rather than cosmetic.
// Handles are encoded fds: H = fd + 0x40000000.

/* Mono's FileStream(SafeFileHandle) treats the handle VALUE as the raw Unix
 * fd: it calls fstat/read/write/lseek directly on handle.ToInt32(), and on
 * dispose releases it through kernel32.CloseHandle (which reaches this shim).
 * Windows-style opaque encodings (fd+1, fd+0x40000000) made every LongFile
 * stream fail in FileStream.Init with "Invalid handle to path [Unknown]".
 * SafeHandleZeroOrMinusOneIsInvalid rejects 0/-1, both of which open() can
 * never return for a new fd, so returning the raw fd is correct here. */
#define REA_H(fd)   ((void *)(intptr_t)(fd))
#define REA_FD(h)   ((int)((intptr_t)(h)))

#define INVALID_HANDLE_VALUE ((void *)(intptr_t)-1)
#define INVALID_FILE_SIZE    ((uint64_t)0xFFFFFFFFFFFFFFFFULL)

#define GENERIC_READ         0x80000000u
#define FILE_SHARE_READ      0x00000001u
#define FILE_SHARE_WRITE     0x00000002u
#define CREATE_ALWAYS        2
#define OPEN_EXISTING        3
#define OPEN_ALWAYS          4
#define FILE_ATTRIBUTE_NORMAL 0x00000080u
#define INVALID_FILE_ATTRIBUTES 0xFFFFFFFFu
#define FILE_FLAG_SEQUENTIAL_SCAN 0x08000000u

static uint8_t rea_attr_of(const struct stat* st)
{
    uint8_t a = FILE_ATTRIBUTE_NORMAL;
    if (S_ISDIR(st->st_mode)) a |= 0x10;              /* FILE_ATTRIBUTE_DIRECTORY */
    if (!(st->st_mode & S_IWUSR)) a |= 0x1;           /* FILE_ATTRIBUTE_READONLY  */
    return a;
}

static void rea_to_utf16(const char* in, uint16_t* out, size_t outChars)
{
    size_t i = 0;
    if (!out || outChars == 0) return;
    for (; in && in[i] && i + 1 < outChars; i++) out[i] = (uint16_t)(uint8_t)in[i];
    out[i] = 0;
}

// Mono hands us Win32 extended-length paths, which on Unix arrive as
//   \\?/Users/<you>/Library/Application Support/REA/Cities Skylines II/version
// realpath(), stat() and open() all reject that, and the fallback in
// GetFullPathName then produced "<cwd>/\\?/Users/...". Every long-path access
// failed with
//   FileNotFoundException: \\?\/Users/.../version
// Normalise here so *every* path-taking entry point benefits, not just
// GetFullPathName: strip the prefix, then convert UTF-16 -> UTF-8 with
// backslashes folded to forward slashes.
static void rea_from_utf16(const uint16_t* in, char* out, size_t outBytes)
{
    if (!out || outBytes == 0) return;
    out[0] = '\0';
    if (!in) return;

    size_t i = 0;
    // \\?\ or \\.\ prefix
    if (in[0] == '\\' && in[1] == '\\' && (in[2] == '?' || in[2] == '.') &&
        (in[3] == '\\' || in[3] == '/')) {
        i = 4;
        while (in[i] == '\\') i++;      // \\?\UNC\server\... -> server\...
    }

    size_t k = 0;
    for (; in[i] && k + 1 < outBytes; i++) {
        char c = (char)(in[i] < 0x80 ? in[i] : '?');
        out[k++] = (c == '\\') ? '/' : c;
    }
    out[k] = '\0';
}

/* WIN32_FILE_ATTRIBUTE_DATA */
typedef struct {
    uint32_t dwFileAttributes;
    uint32_t ftCreationTimeLow; uint32_t ftCreationTimeHigh;
    uint32_t ftLastAccessTimeLow; uint32_t ftLastAccessTimeHigh;
    uint32_t ftLastWriteTimeLow; uint32_t ftLastWriteTimeHigh;
    uint32_t nFileSizeHigh; uint32_t nFileSizeLow;
} rea_fad;

/* Colossal.IO / mscorlib marshal this exact WIN32_FIND_DATAW layout. */
typedef struct {
    uint32_t dwFileAttributes;
    uint32_t ftCreationTimeLow; uint32_t ftCreationTimeHigh;
    uint32_t ftLastAccessTimeLow; uint32_t ftLastAccessTimeHigh;
    uint32_t ftLastWriteTimeLow; uint32_t ftLastWriteTimeHigh;
    uint32_t nFileSizeHigh; uint32_t nFileSizeLow;
    uint32_t dwReserved0; uint32_t dwReserved1;
    uint16_t cFileName[260];
    uint16_t cAlternate[14];
} rea_find_data;

// --- directory enumeration ------------------------------------------------
//
// Colossal.IO enumerates the Content tree with FindFirstFile/FindNextFile and
// the shim implemented neither, so AssetDatabase.FileSystemDataSource could not
// scan anything and startup died in IOUtils. Enumerate with opendir/readdir;
// a wildcard pattern is narrowed to a prefix/suffix match, which is all these
// callers use ("*.cok", "*", "subdir\\*").
typedef struct {
    void*          base;      /* DIR* */
    char           dir[PATH_MAX];     /* directory being walked */
    char           pattern[PATH_MAX]; /* original wildcard, e.g. *.cok */
    int            isWildcard;
} rea_find_ctx;

static int rea_wildcard_match(const char* pat, const char* name)
{
    if (!strcmp(pat, "*") || !strcmp(pat, "*.*")) return 1;
    size_t plen = strlen(pat);
    if (plen >= 2 && pat[0] == '*' && pat[plen - 1] == '*')
        return strstr(name, pat + 1) != NULL;                 /* *mid* */
    if (plen >= 1 && pat[plen - 1] == '*')
        return !strncmp(name, pat, plen - 1);                  /* pre* */
    if (plen >= 1 && pat[0] == '*')
        return strstr(name, pat + 1) != NULL;                  /* *suf */
    return !strcmp(pat, name);
}

static int32_t rea_fill_find(void* h, rea_find_data* out)
{
    rea_find_ctx* c = (rea_find_ctx*)h;
    struct dirent* de;
    while ((de = readdir((DIR*)c->base)) != NULL) {
        if (!strcmp(de->d_name, ".") || !strcmp(de->d_name, "..")) continue;
        if (c->isWildcard && !rea_wildcard_match(c->pattern, de->d_name)) continue;

        memset(out, 0, sizeof(*out));
        char full[PATH_MAX * 4];
        snprintf(full, sizeof(full), "%s/%s", c->dir, de->d_name);
        struct stat st;
        if (stat(full, &st) == 0) {
            out->dwFileAttributes = rea_attr_of(&st);
            out->nFileSizeHigh  = (uint32_t)((uint64_t)st.st_size >> 32);
            out->nFileSizeLow   = (uint32_t)((uint64_t)st.st_size & 0xFFFFFFFFu);
        }
        size_t nl = strlen(de->d_name);
        for (size_t i = 0; i < nl && i < 259; i++)
            out->cFileName[i] = (uint16_t)(uint8_t)de->d_name[i];
        out->cFileName[nl < 259 ? nl : 259] = 0;
        return 1;
    }
    return 0;
}

void* FindFirstFileW(const uint16_t* name, rea_find_data* data)
{
    char pat[PATH_MAX * 4];
    rea_from_utf16(name, pat, sizeof(pat));
    fprintf(stderr, "[shim] FindFirstFileW path=[%s]\n", pat); fflush(stderr);
    if (!pat[0]) return INVALID_HANDLE_VALUE;

    rea_find_ctx* c = (rea_find_ctx*)calloc(1, sizeof(rea_find_ctx));
    if (!c) return INVALID_HANDLE_VALUE;

    /* Split "dir/pattern" so opendir gets the directory. Capture the leaf first:
       slash is used again after dirpart is truncated. */
    char leaf[PATH_MAX];
    char dirpart[PATH_MAX * 4];
    snprintf(dirpart, sizeof(dirpart), "%s", pat);
    char* slash = strrchr(dirpart, '/');
    snprintf(leaf, sizeof(leaf), "%s", slash ? slash + 1 : pat);
    if (slash) *slash = '\0'; else strcpy(dirpart, ".");

    DIR* d = opendir(dirpart[0] ? dirpart : ".");
    if (!d) { free(c); rea_set_errno(ENOENT); return INVALID_HANDLE_VALUE; }
    c->base = d;

    /* Keep the directory and the *original* wildcard separate. Matching the
       full path pattern against the bare filename filtered out every entry. */
    char resolved[PATH_MAX * 4];
    snprintf(c->dir, sizeof(c->dir), "%s",
             realpath(dirpart[0] ? dirpart : ".", resolved) ? resolved : dirpart);
    snprintf(c->pattern, sizeof(c->pattern), "%s", leaf);
    c->isWildcard = strchr(leaf, '*') || strchr(leaf, '?');
    if (!c->isWildcard) snprintf(c->pattern, sizeof(c->pattern), "*");

    if (!rea_fill_find(c, data)) {
        closedir(d);
        free(c);
        rea_set_errno(ENOENT);
        errno = ENOENT;
        return INVALID_HANDLE_VALUE;
    }
    rea_last_error = 0;
    errno = 0;
    return c;
}

int32_t FindNextFileW(void* h, rea_find_data* data)
{
    if (!h || h == INVALID_HANDLE_VALUE) {
        fprintf(stderr, "[shim] FindNextFileW invalid handle=%p\n", h);
        rea_last_error = 6;
        return 0;
    }
    int r = rea_fill_find(h, data);
    rea_last_error = r ? 0 : 18;   /* ERROR_NO_MORE_FILES */
    errno = r ? 0 : 18;
    fprintf(stderr, "[shim] FindNextFileW handle=%p result=%d error=%u\n", h, r, rea_last_error);
    fflush(stderr);
    return r;
}

int32_t FindClose(void* h)
{
    if (!h || h == INVALID_HANDLE_VALUE) return 0;
    rea_find_ctx* c = (rea_find_ctx*)h;
    if (c->base) closedir((DIR*)c->base);
    free(c);
    rea_last_error = 0;
    return 1;
}

int32_t CloseHandle(void* h)
{
    if (!h || h == INVALID_HANDLE_VALUE) return 0;
    int fd = REA_FD(h);
    if (fd < 0) return 0;
    return close(fd) == 0 ? 1 : 0;
}

void* FindFirstFile(const uint16_t* n, rea_find_data* d)
{ return FindFirstFileW(n, d); }
int32_t FindNextFile(void* h, rea_find_data* d) { return FindNextFileW(h, d); }

/* Mono's System.IO.Enumeration.FileSystemEnumerator (mscorlib.dll) imports
   FindFirstFileExW, not FindFirstFileW. Without this export the P/Invoke is
   unresolved and directory enumeration throws "Windows error 1" from
   FindNextEntry, which is what breaks EmptyFolder / HandleUserFolderVersion /
   AssetDatabase.PopulateFromDataSource in the game. Forward the Ex variant to
   the same WIN32_FIND_DATAW-writing implementation; Mono only uses
   FindExInfoStandard / FindExSearchNameMatch, so the extra args are inert. */
void* FindFirstFileExW(const uint16_t* name, int32_t infoLevel, void* data,
                       int32_t searchOp, void* searchFilter, uint32_t flags)
{
    (void)infoLevel; (void)searchOp; (void)searchFilter; (void)flags;
    return FindFirstFileW(name, (rea_find_data*)data);
}
void* FindFirstFileEx(const uint16_t* name, int32_t infoLevel, void* data,
                      int32_t searchOp, void* searchFilter, uint32_t flags)
{
    return FindFirstFileExW(name, infoLevel, data, searchOp, searchFilter, flags);
}

// --- handle -> path -------------------------------------------------------
//
// Colossal.IO P/Invokes GetFinalPathNameByHandle. Without it Mono cannot map a
// handle back to a path, so every file exception reports
//   IOException: Invalid handle to path "[Unknown]"
// which hides the real failure. macOS can recover a path from an fd with
// fcntl(fd, F_GETPATH), which is the direct equivalent.
uint32_t GetFinalPathNameByHandleW(void* h, uint16_t* buf, uint32_t bufLen,
                                   uint32_t flags)
{
    (void)flags;
    if (!h || h == INVALID_HANDLE_VALUE || !buf || bufLen == 0) return 0;
    int fd = REA_FD(h);
    if (fd < 0) return 0;

    char p[PATH_MAX * 4];
    int pathResult = fcntl(fd, F_GETPATH, p);
    fprintf(stderr, "[shim] GetFinalPathNameByHandleW handle=%p fd=%d result=%d errno=%d\n",
            h, fd, pathResult, errno);
    fflush(stderr);
    if (pathResult != 0) return 0;

    // UTF-8 -> UTF-16
    size_t m = strlen(p);
    if (m + 1 > bufLen / sizeof(uint16_t)) return (uint32_t)((m + 1) * sizeof(uint16_t));
    for (size_t i = 0; i <= m; i++) buf[i] = (uint16_t)(uint8_t)p[i];
    return (uint32_t)((m + 1) * sizeof(uint16_t));
}

uint32_t GetFinalPathNameByHandle(void* h, uint16_t* buf, uint32_t bufLen,
                                  uint32_t flags)
{ return GetFinalPathNameByHandleW(h, buf, bufLen, flags); }

int32_t GetFileAttributesExW(const uint16_t* name, int32_t level, void* data);

int32_t GetFileAttributesEx(const char* name, int32_t level, void* data)
{
    /* treat name as UTF-8 path, convert to wide */
    size_t len = strlen(name);
    uint16_t wpath[PATH_MAX * 4];
    for (size_t i = 0; i <= len && i < PATH_MAX*4 - 1; i++) wpath[i] = (uint16_t)(unsigned char)name[i];
    return GetFileAttributesExW(wpath, level, data);
}

int32_t GetFileAttributesExW(const uint16_t* name, int32_t level, void* data)
{
    char path[PATH_MAX * 4];
    struct stat st;
    rea_from_utf16(name, path, sizeof(path));
    { const char *tp = getenv("CS2_SHIM_TRACE"); if (tp && *tp) { fprintf(stderr, "[shim] GFA %s\n", path); fflush(stderr); } }
    if (stat(path, &st) != 0) { rea_last_error = 2; return 0; } /* FILE_NOT_FOUND */
    rea_last_error = 0;   /* success: do not leave a stale error for Mono's
                             FileSystemEnumerator.GetLastWin32Error() */
    if (level == 0 && data) {
        rea_fad* f = (rea_fad*)data;
        memset(f, 0, sizeof(*f));
        f->dwFileAttributes = rea_attr_of(&st);
        f->nFileSizeHigh = (uint32_t)((uint64_t)st.st_size >> 32);
        f->nFileSizeLow  = (uint32_t)((uint64_t)st.st_size & 0xFFFFFFFFu);
    }
    return 1;                                        /* TRUE (success) */
}

uint32_t GetFileAttributesW(const uint16_t* name)
{
    char path[PATH_MAX * 4];
    struct stat st;
    rea_from_utf16(name, path, sizeof(path));
    if (stat(path, &st) != 0) return INVALID_FILE_ATTRIBUTES;
    return rea_attr_of(&st);
}

int32_t SetFileAttributesW(const uint16_t*, uint32_t) { return 0; }

static int rea_mkdirs(const char* path)
{
    char copy[PATH_MAX * 4];
    snprintf(copy, sizeof(copy), "%s", path);
    size_t n = strlen(copy);
    while (n > 1 && copy[n - 1] == '/') copy[--n] = '\0';
    for (char* p = copy + 1; *p; ++p) {
        if (*p != '/') continue;
        *p = '\0';
        if (mkdir(copy, 0755) != 0 && errno != EEXIST) return 0;
        *p = '/';
    }
    if (mkdir(copy, 0755) != 0 && errno != EEXIST) return 0;
    return 1;
}

int32_t CreateDirectoryW(const uint16_t* name, void* securityAttributes)
{
    (void)securityAttributes;
    char path[PATH_MAX * 4];
    rea_from_utf16(name, path, sizeof(path));
    int ok = rea_mkdirs(path);
    rea_last_error = ok ? 0 : rea_win32_from_errno(errno);
    errno = ok ? 0 : errno;
    return ok;
}

int32_t CreateDirectory(const char* name, void* securityAttributes)
{
    (void)securityAttributes;
    int ok = rea_mkdirs(name ? name : "");
    rea_last_error = ok ? 0 : rea_win32_from_errno(errno);
    return ok;
}

void* CreateFileW(const uint16_t* name, uint32_t access, uint32_t share,
                  void* secAttrs, uint32_t disposition, uint32_t flags,
                  void* templateFile)
{
    char path[PATH_MAX * 4];
    (void)secAttrs; (void)flags; (void)templateFile;
    rea_from_utf16(name, path, sizeof(path));

#ifdef REA_TRACE
    fprintf(stderr, "[shim] CreateFileW path=[%s] access=0x%x share=0x%x disp=%u\n",
            path, access, share, disposition);
#endif

    int flags_o = 0;
    if (!(access & GENERIC_READ)) flags_o |= O_WRONLY; else flags_o |= O_RDONLY;
    /* GENERIC_WRITE = 0x40000000: widen an existing RDONLY access to RDWR */
    if ((access & 0x40000000u) && (flags_o & O_ACCMODE) == O_RDONLY)
        flags_o = (flags_o & ~O_ACCMODE) | O_RDWR;

    switch (disposition) {
    case CREATE_ALWAYS: flags_o |= O_CREAT | O_TRUNC; break;
    case OPEN_EXISTING: break;
    case OPEN_ALWAYS:   flags_o |= O_CREAT; break;
    default:
#ifdef REA_TRACE
        fprintf(stderr, "[shim]   -> UNSUPPORTED disposition %u\n", disposition);
#endif
        return INVALID_HANDLE_VALUE;
    }
    (void)share;

    int fd = open(path, flags_o, 0644);
    int openErr = fd < 0 ? errno : 0;
    /* Windows lets CreateFile open a DIRECTORY; POSIX open() gives EISDIR.
       Colossal's asset pipeline opens the user data folder this way. */
    if (fd < 0 && openErr == EISDIR) {
        int dfd = open(path, O_RDONLY | O_DIRECTORY);
        if (dfd >= 0) { fd = dfd; openErr = 0; }
    }
    fprintf(stderr, "[shim] CreateFileW path=[%s] access=0x%x disp=%u fd=%d errno=%d\n",
            path, access, disposition, fd, openErr);
    fflush(stderr);
#ifdef REA_TRACE
    fprintf(stderr, "[shim]   open -> fd=%d (%s)\n", fd, fd < 0 ? strerror(errno) : "ok");
#endif
    if (fd >= 0) rea_last_error = 0;   /* successful CreateFile: clear stale
                                          last-error (Mono reads it after the
                                          next enumeration step) */
    return fd < 0 ? INVALID_HANDLE_VALUE : REA_H(fd);
}

uint32_t DeleteFileA(const char* name)
{
    return unlink(name) == 0 ? 1 : 0;
}

int32_t DeleteFileW(const uint16_t* name)
{
    char path[PATH_MAX * 4];
    rea_from_utf16(name, path, sizeof(path));
    return unlink(path) == 0 ? 1 : 0;
}

int32_t DeleteFile(const char* name) { return DeleteFileA(name); }

int32_t GetFileType(void* h)
{
    (void)h;
    return 1;   /* FILE_TYPE_DISK */
}

/* ------------------------------------------------------------------
 * BCrypt / timezone additions.
 * The rebuilt Mono's System.dll routes Guid.NewGuid through
 * Interop+BCrypt.BCryptGenRandom and DateTime through
 * GetTimeZoneInformation. Neither exists on macOS; provide them.
 * ------------------------------------------------------------------ */

/* NTSTATUS 0 == success. BCryptGenRandom(alg, buf, len, flags) */
long BCryptGenRandom(void *alg, unsigned char *buf, unsigned int len, unsigned int flags) {
    (void)alg; (void)flags;
    if (buf == NULL) return (long)0xC000000D; /* STATUS_INVALID_PARAMETER */
    if (len == 0) return 0;
    arc4random_buf(buf, (size_t)len);
    return 0;
}
long BCryptCloseAlgorithmProvider(void *h, unsigned int flags) { (void)h; (void)flags; return 0; }
long BCryptOpenAlgorithmProvider(void **ph, const void *alg, const void *impl, unsigned int flags) {
    (void)alg; (void)impl; (void)flags;
    if (ph) *ph = (void *)1;
    return 0;
}

/* TIME_ZONE_INFORMATION is 172 bytes; fill with UTC (bias 0). */
typedef struct {
    int Bias;
    unsigned short StandardName[32];
    unsigned short StandardDate[8];
    int StandardBias;
    unsigned short DaylightName[32];
    unsigned short DaylightDate[8];
    int DaylightBias;
} CS2_TZI;

int GetTimeZoneInformation(CS2_TZI *out) {
    if (out == NULL) return 0xFFFFFFFF;
    memset(out, 0, sizeof(*out));
    /* TIME_ZONE_ID_UNKNOWN == 0; bias 0 means UTC */
    return 0;
}
int GetDynamicTimeZoneInformation(CS2_TZI *out) { return GetTimeZoneInformation(out); }

/* RtlGenRandom == SystemFunction036 on Windows */
int SystemFunction036(void *buf, unsigned int len) {
    if (buf == NULL || len == 0) return 0;
    arc4random_buf(buf, (size_t)len);
    return 1;
}

/* ---- NTDLL file/directory APIs used by Mono's FileSystemWatcher ---- */
/* All take (handle, ..., IO_STATUS_BLOCK*, ...). Returning a non-zero
   NTSTATUS means "unsupported"; the watcher then falls back to polling,
   which is correct on macOS. Zero would claim data was written. */
long NtQueryDirectoryFile(void) { return (long)0xC0000002; } /* STATUS_NOT_IMPLEMENTED */
long NtQueryDirectoryFileEx(void) { return (long)0xC0000002; }
long NtQueryInformationFile(void) { return (long)0xC0000002; }
long NtSetInformationFile(void) { return (long)0xC0000002; }
long NtQueryVolumeInformationFile(void) { return (long)0xC0000002; }
long NtQuerySystemInformation(void) { return (long)0xC0000002; }
long NtQueryObject(void) { return (long)0xC0000002; }
long NtCreateFile(void) { return (long)0xC0000002; }
long NtOpenFile(void) { return (long)0xC0000002; }
long NtClose(void *h) { (void)h; return 0; }
long NtFsControlFile(void) { return (long)0xC0000002; }

/* STATUS_NOT_IMPLEMENTED (0xC0000002) -> ERROR_CALL_NOT_IMPLEMENTED (120) */
unsigned int RtlNtStatusToDosError(long status) {
    switch (status) {
    case 0: return 0;
    case (long)0xC0000002: return 120; /* ERROR_CALL_NOT_IMPLEMENTED */
    case (long)0xC000000D: return 87;  /* ERROR_INVALID_PARAMETER */
    case (long)0xC0000034: return 2;   /* ERROR_FILE_NOT_FOUND */
    default: return 1;                 /* ERROR_INVALID_FUNCTION */
    }
}
