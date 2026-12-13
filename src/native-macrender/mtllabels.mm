// Diagnostic (CS2_MTL_LABELS=1 only): label Unity's Metal encoders so Instruments' Metal System Trace can tell passes apart.
// Render encoders: "R <w>x<h> c<n>:<fmt0> d:<depthfmt> <texture label>"; compute encoders: "C" + labels of the pipelines bound
// during the encoder (appended at endEncoding); blit: "B". No extra GPU work, no extra encoders.
#import <Foundation/Foundation.h>
#import <Metal/Metal.h>
#import <objc/runtime.h>
#include <cstdio>
#include <cstdlib>

static NSString *RenderLabel(MTLRenderPassDescriptor *d) {
    id<MTLTexture> t = d.colorAttachments[0].texture; int n = 0;
    for (int i = 0; i < 8; i++) if (d.colorAttachments[i].texture) n++;
    id<MTLTexture> dt = d.depthAttachment.texture;
    id<MTLTexture> ref = t ? t : dt;
    return [NSString stringWithFormat:@"R %lux%lu c%d:%lu d:%lu %@", (unsigned long)ref.width, (unsigned long)ref.height, n,
            (unsigned long)(t ? t.pixelFormat : 0), (unsigned long)(dt ? dt.pixelFormat : 0), ref.label ?: @""];
}

static const void *kPipes = &kPipes;
static void SwizzleCompute(Class c);

static void Swz(Class c, SEL s, IMP imp, IMP *orig) {
    Method m = class_getInstanceMethod(c, s); if (!m) return;
    *orig = method_setImplementation(m, imp);
}

static IMP oRender, oCompute, oComputeD, oComputeT, oBlit, oParallel, oSetPipe, oEnd;
static id hRender(id self, SEL s, MTLRenderPassDescriptor *d) {
    id e = ((id (*)(id, SEL, id))oRender)(self, s, d); [e setLabel:RenderLabel(d)]; return e;
}
static id hParallel(id self, SEL s, MTLRenderPassDescriptor *d) {
    id e = ((id (*)(id, SEL, id))oParallel)(self, s, d); [e setLabel:[@"P " stringByAppendingString:RenderLabel(d)]]; return e;
}
static id Tag(id e) { if (e) { SwizzleCompute([e class]); [e setLabel:@"C"]; } return e; }
static id hCompute(id self, SEL s) { return Tag(((id (*)(id, SEL))oCompute)(self, s)); }
static id hComputeD(id self, SEL s, id d) { return Tag(((id (*)(id, SEL, id))oComputeD)(self, s, d)); }
static id hComputeT(id self, SEL s, MTLDispatchType t) { return Tag(((id (*)(id, SEL, MTLDispatchType))oComputeT)(self, s, t)); }
static id hBlit(id self, SEL s) { id e = ((id (*)(id, SEL))oBlit)(self, s); [e setLabel:@"B"]; return e; }
static void hSetPipe(id self, SEL s, id<MTLComputePipelineState> p) {
    NSMutableOrderedSet *set = objc_getAssociatedObject(self, kPipes);
    if (!set) { set = [NSMutableOrderedSet new]; objc_setAssociatedObject(self, kPipes, set, OBJC_ASSOCIATION_RETAIN_NONATOMIC); }
    if (set.count < 6) [set addObject:p.label ?: @"?"];
    ((void (*)(id, SEL, id))oSetPipe)(self, s, p);
}
static void hEnd(id self, SEL s) {
    NSMutableOrderedSet *set = objc_getAssociatedObject(self, kPipes);
    if (set.count) [self setLabel:[@"C " stringByAppendingString:[set.array componentsJoinedByString:@","]]];
    ((void (*)(id, SEL))oEnd)(self, s);
}
static void SwizzleCompute(Class c) {
    static Class done = nil; if (done == c) return; if (done) return; done = c;
    Swz(c, @selector(setComputePipelineState:), (IMP)hSetPipe, &oSetPipe);
    Swz(c, @selector(endEncoding), (IMP)hEnd, &oEnd);
}

__attribute__((constructor)) static void InstallLabels() {
    if (!getenv("CS2_MTL_LABELS")) return;
    id<MTLDevice> dev = MTLCreateSystemDefaultDevice();
    id<MTLCommandBuffer> cb = [[dev newCommandQueue] commandBuffer];
    Class c = [cb class];
    Swz(c, @selector(renderCommandEncoderWithDescriptor:), (IMP)hRender, &oRender);
    Swz(c, @selector(parallelRenderCommandEncoderWithDescriptor:), (IMP)hParallel, &oParallel);
    Swz(c, @selector(computeCommandEncoder), (IMP)hCompute, &oCompute);
    Swz(c, @selector(computeCommandEncoderWithDescriptor:), (IMP)hComputeD, &oComputeD);
    Swz(c, @selector(computeCommandEncoderWithDispatchType:), (IMP)hComputeT, &oComputeT);
    Swz(c, @selector(blitCommandEncoder), (IMP)hBlit, &oBlit);
    fprintf(stderr, "[cs2-mtl] encoder labels on (%s)\n", class_getName(c));
}
