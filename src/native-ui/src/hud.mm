// Performance HUD (MangoHud-style) drawn as a native AppKit view above the game and the UI page.
// Native so MetalFX frame generation never interpolates it. Toggled with F3 (Fn+F3 on a Mac keyboard);
// the state is remembered in NSUserDefaults (CS2PerfHUD).
//
// Fed by Cs2Mac.MacHud every frame: cs2hud_frame (frame time) and cs2hud_info (fps, resolution, upscaler).
// Samples by itself, 4x a second: process CPU, memory footprint, GPU utilisation + GPU memory (IOKit, AGX).
//
// Also holds the "mouse is over the UI" flag the page reports (cs2_ui_mouse_over), see macos_host.mm kInputDispatch.
#import <AppKit/AppKit.h>
#import <IOKit/IOKitLib.h>
#import <Metal/Metal.h>
#import <mach/mach.h>
#include <atomic>
#include <initializer_list>
#include <sys/sysctl.h>

static std::atomic<int> gOverUI{0};
extern "C" void cs2hud_set_over(int v) { gOverUI = v; }
extern "C" __attribute__((visibility("default"))) int cs2_ui_mouse_over(void) { return gOverUI.load(); }

namespace {
constexpr int kHist = 180;
float gFt[kHist]; int gFtN = 0, gFtI = 0;
float gRendered = 0, gShown = 0, gScale = 0; int gW = 0, gH = 0, gFG = 0; NSString *gUpscaler = @"";
double gCpu = 0, gGpu = -1; uint64_t gMem = 0, gGpuMem = 0; NSString *gGpuName = nil;
uint64_t gLastCpuNs = 0; double gLastWall = 0;
id gKeyMonitor = nil;

uint64_t ProcCpuNs() {
    task_thread_times_info_data_t tt; mach_msg_type_number_t n = TASK_THREAD_TIMES_INFO_COUNT;
    task_basic_info_64_data_t bi; mach_msg_type_number_t bn = TASK_BASIC_INFO_64_COUNT;
    uint64_t ns = 0;
    if (task_info(mach_task_self(), TASK_THREAD_TIMES_INFO, (task_info_t)&tt, &n) == KERN_SUCCESS)
        ns += (uint64_t)(tt.user_time.seconds + tt.system_time.seconds) * 1000000000ull + (uint64_t)(tt.user_time.microseconds + tt.system_time.microseconds) * 1000ull;
    if (task_info(mach_task_self(), TASK_BASIC_INFO_64, (task_info_t)&bi, &bn) == KERN_SUCCESS)  // threads that already ended
        ns += (uint64_t)(bi.user_time.seconds + bi.system_time.seconds) * 1000000000ull + (uint64_t)(bi.user_time.microseconds + bi.system_time.microseconds) * 1000ull;
    return ns;
}

void SampleSystem() {
    // CPU: process time over wall time, as a share of all cores (like MangoHud's total CPU load)
    double now = clock_gettime_nsec_np(CLOCK_UPTIME_RAW) / 1e9; uint64_t c = ProcCpuNs();
    static int cores = 0; if (!cores) { size_t sz = sizeof cores; sysctlbyname("hw.logicalcpu", &cores, &sz, nullptr, 0); if (cores <= 0) cores = 1; }
    if (gLastWall > 0 && now > gLastWall) gCpu = (double)(c - gLastCpuNs) / 1e9 / (now - gLastWall) / cores * 100.0;
    gLastCpuNs = c; gLastWall = now;
    // memory footprint (what Activity Monitor shows)
    task_vm_info_data_t vm; mach_msg_type_number_t vn = TASK_VM_INFO_COUNT;
    if (task_info(mach_task_self(), TASK_VM_INFO, (task_info_t)&vm, &vn) == KERN_SUCCESS) gMem = vm.phys_footprint;
    // GPU: IOAccelerator PerformanceStatistics
    io_iterator_t it = 0;
    if (IOServiceGetMatchingServices(kIOMainPortDefault, IOServiceMatching("IOAccelerator"), &it) == KERN_SUCCESS) {
        io_object_t o;
        while ((o = IOIteratorNext(it))) {
            CFMutableDictionaryRef props = nullptr;
            if (IORegistryEntryCreateCFProperties(o, &props, kCFAllocatorDefault, 0) == KERN_SUCCESS && props) {
                NSDictionary *d = (__bridge_transfer NSDictionary *)props;
                NSDictionary *ps = d[@"PerformanceStatistics"];
                if ([ps isKindOfClass:NSDictionary.class]) {
                    if (ps[@"Device Utilization %"]) gGpu = [ps[@"Device Utilization %"] doubleValue];
                    if (ps[@"In use system memory"]) gGpuMem = [ps[@"In use system memory"] unsignedLongLongValue];
                }
            }
            IOObjectRelease(o);
        }
        IOObjectRelease(it);
    }
    if (!gGpuName) { id<MTLDevice> dev = MTLCreateSystemDefaultDevice(); gGpuName = dev.name ?: @"GPU"; }
}
}  // namespace

@interface CS2HudView : NSView
@end

@implementation CS2HudView
- (BOOL)isFlipped { return YES; }
- (NSView *)hitTest:(NSPoint)p { return nil; }  // never takes input

static NSColor *RGB(int hex) { return [NSColor colorWithSRGBRed:((hex >> 16) & 255) / 255.0 green:((hex >> 8) & 255) / 255.0 blue:(hex & 255) / 255.0 alpha:1]; }

- (void)drawRect:(NSRect)r {
    // MangoHud defaults: translucent black panel, coloured labels, white values, green frame-time graph
    [[NSColor colorWithWhite:0 alpha:0.6] setFill];
    [[NSBezierPath bezierPathWithRoundedRect:self.bounds xRadius:6 yRadius:6] fill];
    NSFont *lab = [NSFont monospacedSystemFontOfSize:13 weight:NSFontWeightBold];
    NSFont *val = [NSFont monospacedDigitSystemFontOfSize:14 weight:NSFontWeightSemibold];
    NSFont *unit = [NSFont systemFontOfSize:10.5 weight:NSFontWeightMedium];
    NSFont *small = [NSFont systemFontOfSize:11 weight:NSFontWeightRegular];
    NSColor *white = NSColor.whiteColor, *dim = [NSColor colorWithWhite:1 alpha:0.6];
    __block CGFloat y = 8;
    void (^row)(NSString *, NSColor *, NSArray *) = ^(NSString *label, NSColor *lc, NSArray *cols) {
        [label drawAtPoint:NSMakePoint(10, y + 1) withAttributes:@{NSFontAttributeName: lab, NSForegroundColorAttributeName: lc}];
        CGFloat x = 62;
        for (NSUInteger i = 0; i + 1 < cols.count; i += 2) {
            NSString *v = cols[i], *u = cols[i + 1];
            NSSize vs = [v sizeWithAttributes:@{NSFontAttributeName: val}];
            CGFloat right = x + 46;  // values right-aligned in 46 pt columns
            [v drawAtPoint:NSMakePoint(right - vs.width, y) withAttributes:@{NSFontAttributeName: val, NSForegroundColorAttributeName: white}];
            [u drawAtPoint:NSMakePoint(right + 3, y + 3) withAttributes:@{NSFontAttributeName: unit, NSForegroundColorAttributeName: dim}];
            x = right + 34;
        }
        y += 20;
    };
    NSString *(^gb)(uint64_t) = ^(uint64_t b) { return [NSString stringWithFormat:@"%.1f", b / 1073741824.0]; };
    row(@"GPU", RGB(0x2e9762), @[gGpu >= 0 ? [NSString stringWithFormat:@"%.0f", gGpu] : @"–", @"%", gb(gGpuMem), @"GiB"]);
    row(@"CPU", RGB(0x2e97cb), @[[NSString stringWithFormat:@"%.0f", gCpu], @"%"]);
    row(@"RAM", RGB(0xc26693), @[gb(gMem), @"GiB"]);
    // frame time from the history (last frame), fps = shown (with frame generation) or rendered
    float last = gFtN ? gFt[(gFtI + kHist - 1) % kHist] : 0;
    float fps = gShown > 0 ? gShown : gRendered;
    row(gFG ? @"FPS" : @"FPS", RGB(0xeb5b5b), @[[NSString stringWithFormat:@"%.0f", fps], @"FPS", [NSString stringWithFormat:@"%.1f", last], @"ms"]);
    if (gFG && gShown > 0) {
        NSString *s = [NSString stringWithFormat:@"rendered %.0f · generated %.0f", gRendered, MAX(0.f, gShown - gRendered)];
        [s drawAtPoint:NSMakePoint(62, y - 3) withAttributes:@{NSFontAttributeName: small, NSForegroundColorAttributeName: dim}];
        y += 14;
    }

    // frame-time graph: last kHist frames, scale 0..max(50 ms, peak)
    NSRect g = NSMakeRect(10, y + 4, self.bounds.size.width - 20, 46);
    [[NSColor colorWithWhite:1 alpha:0.06] setFill]; NSRectFill(g);
    float peak = 50; for (int i = 0; i < gFtN; i++) peak = MAX(peak, gFt[i]);
    peak = MIN(peak, 250.f);
    for (float ms : {16.7f, 33.3f}) {  // 60 / 30 fps guides
        CGFloat gy = NSMaxY(g) - g.size.height * ms / peak;
        [[NSColor colorWithWhite:1 alpha:0.14] setFill]; NSRectFill(NSMakeRect(g.origin.x, gy, g.size.width, 0.5));
    }
    if (gFtN > 1) {
        NSBezierPath *p = [NSBezierPath bezierPath]; p.lineWidth = 1.3; p.lineJoinStyle = NSLineJoinStyleRound;
        for (int i = 0; i < gFtN; i++) {
            float v = MIN(gFt[(gFtI - gFtN + i + kHist) % kHist], peak);
            NSPoint pt = NSMakePoint(g.origin.x + g.size.width * i / (kHist - 1), NSMaxY(g) - g.size.height * v / peak);
            i ? [p lineToPoint:pt] : [p moveToPoint:pt];
        }
        [RGB(0x00ff00) setStroke]; [p stroke];
    }
    y = NSMaxY(g) + 6;
    NSMutableString *info = [NSMutableString stringWithFormat:@"%dx%d", gW, gH];
    if (gScale > 0) [info appendFormat:@" · render %.0f%%", gScale * 100];
    if (gUpscaler.length) [info appendFormat:@" · %@", gUpscaler];
    if (gFG) [info appendString:@" · FG"];
    [info drawAtPoint:NSMakePoint(10, y) withAttributes:@{NSFontAttributeName: small, NSForegroundColorAttributeName: white}];
    y += 15;
    [[NSString stringWithFormat:@"Metal · %@ · arm64", gGpuName ?: @""] drawAtPoint:NSMakePoint(10, y)
        withAttributes:@{NSFontAttributeName: small, NSForegroundColorAttributeName: dim}];
}
@end

static CS2HudView *gHud = nil;
static NSTimer *gHudTimer = nil;
static BOOL gHudOn = NO;

static NSWindow *GameWindow() {
    for (NSWindow *w in NSApp.windows) if (w.isVisible && w.contentView && w.frame.size.width > 400) return w;
    return nil;
}

static void HudRefresh() {
    NSWindow *w = GameWindow();
    if (!gHudOn || !w) { [gHud removeFromSuperview]; return; }
    if (!gHud) gHud = [[CS2HudView alloc] initWithFrame:NSMakeRect(0, 0, 244, 190)];
    NSView *cv = w.contentView;
    BOOL fg = gFG && gShown > 0;
    CGFloat h = 8 + 20 * 4 + (fg ? 14 : 0) + 50 + 6 + 15 + 15 + 8;
    // below the game's own top-left button (it was covered at 14 pt)
    const CGFloat top = 48;
    NSRect f = NSMakeRect(14, cv.isFlipped ? top : cv.bounds.size.height - top - h, 244, h);
    if (!NSEqualRects(gHud.frame, f)) gHud.frame = f;
    gHud.autoresizingMask = cv.isFlipped ? NSViewMaxYMargin : NSViewMinYMargin;
    // keep it the top-most subview (the UI page's WKWebView is added later and re-attached on resize)
    if (gHud.superview != cv || cv.subviews.lastObject != gHud) [cv addSubview:gHud positioned:NSWindowAbove relativeTo:nil];
    gHud.needsDisplay = YES;
}

static void HudSetOn(BOOL on) {
    gHudOn = on;
    [NSUserDefaults.standardUserDefaults setBool:on forKey:@"CS2PerfHUD"];
    if (on && !gHudTimer) {
        gHudTimer = [NSTimer timerWithTimeInterval:0.1 repeats:YES block:^(NSTimer *t) {
            static int k = 0; if (k++ % 3 == 0) SampleSystem();
            HudRefresh();
        }];
        [NSRunLoop.mainRunLoop addTimer:gHudTimer forMode:NSRunLoopCommonModes];
        SampleSystem();
    }
    if (!on && gHudTimer) { [gHudTimer invalidate]; gHudTimer = nil; }
    HudRefresh();
    fprintf(stderr, "[cs2-hud] performance overlay %s\n", on ? "on" : "off");
}

static void HudInstall() {
    if (gKeyMonitor) return;
    // F3 = kVK_F3 (99). On a Mac keyboard F3 alone is Mission Control, so the user presses Fn+F3.
    gKeyMonitor = [NSEvent addLocalMonitorForEventsMatchingMask:NSEventMaskKeyDown handler:^NSEvent *(NSEvent *e) {
        if (e.keyCode == 99 && !e.isARepeat && !(e.modifierFlags & (NSEventModifierFlagCommand | NSEventModifierFlagOption | NSEventModifierFlagControl)))
            HudSetOn(!gHudOn);
        return e;
    }];
    if ([NSUserDefaults.standardUserDefaults boolForKey:@"CS2PerfHUD"]) HudSetOn(YES);
}

extern "C" __attribute__((visibility("default"))) void cs2hud_frame(float ms) {
    static bool installed = false;
    if (!installed) { installed = true; dispatch_async(dispatch_get_main_queue(), ^{ HudInstall(); }); }
    gFt[gFtI] = ms; gFtI = (gFtI + 1) % kHist; if (gFtN < kHist) gFtN++;
}

extern "C" __attribute__((visibility("default"))) void cs2hud_info(float rendered, float shown, int fg, float scale, int w, int h, const char *upscaler) {
    gRendered = rendered; gShown = shown; gFG = fg; gScale = scale; gW = w; gH = h;
    NSString *u = upscaler ? @(upscaler) : @"";
    if (![u isEqualToString:gUpscaler]) gUpscaler = u;
}

extern "C" __attribute__((visibility("default"))) int cs2hud_visible(void) { return gHudOn ? 1 : 0; }
extern "C" __attribute__((visibility("default"))) void cs2hud_toggle(void) { dispatch_async(dispatch_get_main_queue(), ^{ HudSetOn(!gHudOn); }); }
