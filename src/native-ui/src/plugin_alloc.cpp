// WS-B: plugin-local malloc-backed global new/delete.
//
// The Unity player exports process-wide C++ operator new/delete from
// UnityPlayer.dylib. Our bridge dylib's own C++ allocations (std::vector,
// std::string, `new View`, `new LibraryParamsObj`, ...) bind to those
// Unity operators in the flat namespace. Under Rosetta the Unity allocator
// corrupts its heap when WebKit/Foundation threads and managed finalizers
// interleave, which detonates later inside UnityWebRequest::Create (baseline
// SIGSEGV) or the LibraryParams finalizer (global-interposer SIGABRT).
//
// Defining the operators INSIDE this dylib makes our own references bind
// locally (a definition in the same linkage unit wins over flat-namespace
// lookup), so the bridge uses malloc/free consistently without changing
// allocation behaviour for Unity, WebKit or any other image. This is the
// scoped / narrow counterpart of the process-wide 64814f40 interposer.
//
// No marker globals, no logging, no DYLD_INSERT_LIBRARIES needed.

#include <cstdlib>
#include <new>

#define CS2_MALLOC_ALLOC(size) std::malloc((size) ? (size) : 1)

void *operator new(std::size_t n) { return CS2_MALLOC_ALLOC(n); }
void *operator new[](std::size_t n) { return CS2_MALLOC_ALLOC(n); }
void *operator new(std::size_t n, const std::nothrow_t &) noexcept { return CS2_MALLOC_ALLOC(n); }
void *operator new[](std::size_t n, const std::nothrow_t &) noexcept { return CS2_MALLOC_ALLOC(n); }

void operator delete(void *p) noexcept { std::free(p); }
void operator delete[](void *p) noexcept { std::free(p); }
void operator delete(void *p, const std::nothrow_t &) noexcept { std::free(p); }
void operator delete[](void *p, const std::nothrow_t &) noexcept { std::free(p); }
void operator delete(void *p, std::size_t) noexcept { std::free(p); }
void operator delete[](void *p, std::size_t) noexcept { std::free(p); }

#if __cplusplus >= 201703L
void *operator new(std::size_t n, std::align_val_t a) {
    void *p = nullptr;
    if (posix_memalign(&p, static_cast<std::size_t>(a) < sizeof(void *) ? sizeof(void *) : static_cast<std::size_t>(a), n ? n : 1) != 0) {
        throw std::bad_alloc();
    }
    return p;
}
void *operator new[](std::size_t n, std::align_val_t a) { return ::operator new(n, a); }
void operator delete(void *p, std::align_val_t) noexcept { std::free(p); }
void operator delete[](void *p, std::align_val_t) noexcept { std::free(p); }
void operator delete(void *p, std::size_t, std::align_val_t) noexcept { std::free(p); }
void operator delete[](void *p, std::size_t, std::align_val_t) noexcept { std::free(p); }
#endif
