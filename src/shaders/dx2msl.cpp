// dx2msl <in.dxbc> <out.metal>: HLSLcc wrapper. Prints layout facts on stdout.
#include <cstdio>
#include <vector>
#include <string>
#include "hlslcc.h"
struct Print : HLSLccReflection {
    std::string cb;
    void OnDiagnostics(const std::string &e, int line, bool isError) override { fprintf(stderr, "%s %d %s\n", isError ? "error" : "note", line, e.c_str()); }
    bool OnConstantBuffer(const std::string &n, size_t size, size_t) override { cb = n; printf("cb\t%s\t%zu\n", n.c_str(), size); return true; }
    bool OnConstant(const std::string &n, int offset, SHADER_VARIABLE_TYPE t, int rows, int cols, bool isMatrix, int arraySize, bool) override {
        printf("const\t%s\t%s\t%d\t%d\t%d\t%d\t%d\t%d\n", cb.c_str(), n.c_str(), offset, (int)t, rows, cols, (int)isMatrix, arraySize); return true; }
    void OnConstantBufferBinding(const std::string &n, int b) override { printf("cbbind\t%s\t%d\n", n.c_str(), b); }
    void OnTextureBinding(const std::string &n, int b, int s, bool ms, HLSLCC_TEX_DIMENSION dim, bool uav) override { printf("tex\t%s\t%d\t%d\t%d\t%d\n", n.c_str(), b, s, (int)dim, (int)uav); }
    void OnBufferBinding(const std::string &n, int b, bool uav) override { printf("buf\t%s\t%d\t%d\n", n.c_str(), b, (int)uav); }
    void OnThreadGroupSize(unsigned x, unsigned y, unsigned z) override { printf("tgs\t%u\t%u\t%u\n", x, y, z); }
};
int main(int argc, char **argv) {
    if (argc != 3) return 2;
    FILE *f = fopen(argv[1], "rb"); if (!f) return 2;
    std::vector<char> in; char buf[65536]; size_t n; while ((n = fread(buf, 1, sizeof buf, f)) > 0) in.insert(in.end(), buf, buf + n); fclose(f);
    GlExtensions ext = {}; GLSLCrossDependencyData deps; HLSLccSamplerPrecisionInfo prec; Print refl; GLSLShader out;
    unsigned flags = HLSLCC_FLAG_UNIFORM_BUFFER_OBJECT | HLSLCC_FLAG_INOUT_SEMANTIC_NAMES;
    if (!TranslateHLSLFromMem(in.data(), flags, LANG_METAL, &ext, &deps, prec, refl, &out)) return 1;
    FILE *o = fopen(argv[2], "wb"); fwrite(out.sourceCode.data(), 1, out.sourceCode.size(), o); fclose(o);
    return 0;
}
