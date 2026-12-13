// R7 scaffolding: kernel32 entry points missing from libwin32compat that the save path reaches. Routed per-function via MonoBleedingEdge/etc/mono/config dllentry.
#include <stdint.h>
#include <unistd.h>
#include <errno.h>
#include <limits.h>
#include <stddef.h>
static void from16(const uint16_t* in, char* out, size_t n){ size_t i=0; if(in) for(;in[i]&&i+1<n;i++) out[i]=(in[i]<128)?(char)in[i]:'?'; out[i]=0; } /* ASCII paths only (temp dirs) */
int32_t RemoveDirectory(const char* name){ return rmdir(name?name:"")==0; }
int32_t RemoveDirectoryA(const char* name){ return rmdir(name?name:"")==0; }
int32_t RemoveDirectoryW(const uint16_t* name){ char p[PATH_MAX]; from16(name,p,sizeof p); return rmdir(p)==0; }
