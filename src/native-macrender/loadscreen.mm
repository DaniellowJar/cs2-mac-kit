// Loading screen drawn natively inside the game window (the "clone of loading": menu art, logo, status line, progress bar,
// the same look as the launcher's splash). Replaces the black window the user saw while the engine boots (~35 s) and
// while a save loads: the game's own loading screen is a web page, which cannot paint while the main thread is busy
// loading; a Core Animation layer tree keeps being composited by the window server even then, and its progress bar
// animation runs in the render server, so it keeps moving through long stalls.
//
// C API (called from UnityPluginLoad and from Cs2Mac.dll via P/Invoke, any thread):
//   CS2LS_Show(status)             show the screen (idempotent); attaches to the game window as soon as it exists
//   CS2LS_Set(status, progress)    status text (NULL keeps it); progress 0..1 (<0 keeps the slow automatic creep)
//   CS2LS_Hide()                   fade out and remove
//   CS2LS_IsVisible()
// CS2_NO_LOADSCREEN=1 turns all of it off.
#import <AppKit/AppKit.h>
#import <QuartzCore/QuartzCore.h>
#include <stdlib.h>
#import <objc/runtime.h>

@interface CS2LoadView : NSView
@property(nonatomic, strong) NSImageView *logo;
@property(nonatomic, strong) NSTextField *status;
@property(nonatomic, strong) NSTextField *detail;
@property(nonatomic, strong) CALayer *bg;
@property(nonatomic, strong) CAGradientLayer *shade;
@property(nonatomic, strong) CALayer *track;
@property(nonatomic, strong) CAGradientLayer *fill;
@property(nonatomic, strong) CAGradientLayer *sheen;
@property(nonatomic, assign) double value;
@end

@implementation CS2LoadView

- (NSView *)hitTest:(NSPoint)p { return nil; }  // never take mouse input from the game or its UI
- (BOOL)acceptsFirstResponder { return NO; }
- (BOOL)isFlipped { return NO; }

static NSString *Res(NSString *name, NSString *ext) {
    NSString *p = [[NSBundle mainBundle] pathForResource:name ofType:ext inDirectory:@"loadscreen"];
    return p;
}

- (instancetype)initWithFrame:(NSRect)f {
    if (!(self = [super initWithFrame:f])) return nil;
    self.wantsLayer = YES;
    self.layer.backgroundColor = NSColor.blackColor.CGColor;
    self.layer.zPosition = 100000;  // above the WebView and the performance HUD, whatever order they were added in
    self.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;

    self.bg = [CALayer layer];
    self.bg.contentsGravity = kCAGravityResizeAspectFill;
    self.bg.masksToBounds = YES;
    NSString *bgPath = Res(@"Background", @"jpg");
    if (bgPath) {
        NSImage *img = [[NSImage alloc] initWithContentsOfFile:bgPath];
        CGImageRef cg = [img CGImageForProposedRect:NULL context:nil hints:nil];
        if (cg) self.bg.contents = (__bridge id)cg;
    }
    [self.layer addSublayer:self.bg];

    self.shade = [CAGradientLayer layer];
    self.shade.colors = @[ (id)[NSColor colorWithWhite:0 alpha:0.88].CGColor, (id)[NSColor colorWithWhite:0 alpha:0.25].CGColor,
                           (id)[NSColor colorWithWhite:0 alpha:0.05].CGColor ];
    self.shade.locations = @[ @0, @0.45, @1 ];
    self.shade.startPoint = CGPointMake(0.5, 0); self.shade.endPoint = CGPointMake(0.5, 1);
    [self.layer addSublayer:self.shade];

    self.logo = [[NSImageView alloc] init];
    NSString *lp = Res(@"GameLogo", @"svg");
    if (lp) self.logo.image = [[NSImage alloc] initWithContentsOfFile:lp];
    self.logo.imageScaling = NSImageScaleProportionallyUpOrDown;
    self.logo.wantsLayer = YES;
    self.logo.layer.shadowColor = NSColor.blackColor.CGColor; self.logo.layer.shadowOpacity = 0.6; self.logo.layer.shadowRadius = 12;
    self.logo.layer.shadowOffset = CGSizeZero;
    [self addSubview:self.logo];

    self.status = [NSTextField labelWithString:@"Starting Cities: Skylines II…"];
    self.status.textColor = NSColor.whiteColor;
    [self addSubview:self.status];
    self.detail = [NSTextField labelWithString:@""];
    self.detail.textColor = [NSColor colorWithWhite:1 alpha:0.6];
    [self addSubview:self.detail];

    self.track = [CALayer layer];
    self.track.backgroundColor = [NSColor colorWithWhite:1 alpha:0.18].CGColor;
    self.track.masksToBounds = YES;
    self.fill = [CAGradientLayer layer];
    self.fill.colors = @[ (id)[NSColor colorWithSRGBRed:0.24 green:0.40 blue:1 alpha:1].CGColor,
                          (id)[NSColor colorWithSRGBRed:0.10 green:0.82 blue:1 alpha:1].CGColor ];
    self.fill.startPoint = CGPointMake(0, 0.5); self.fill.endPoint = CGPointMake(1, 0.5);
    self.fill.masksToBounds = YES;
    self.sheen = [CAGradientLayer layer];
    self.sheen.colors = @[ (id)[NSColor colorWithWhite:1 alpha:0].CGColor, (id)[NSColor colorWithWhite:1 alpha:0.55].CGColor,
                           (id)[NSColor colorWithWhite:1 alpha:0].CGColor ];
    self.sheen.startPoint = CGPointMake(0, 0.5); self.sheen.endPoint = CGPointMake(1, 0.5);
    [self.fill addSublayer:self.sheen];
    [self.track addSublayer:self.fill];
    [self.layer addSublayer:self.track];
    [self relayout];
    return self;
}

- (void)setFrameSize:(NSSize)s { [super setFrameSize:s]; [self relayout]; }

- (void)relayout {
    NSRect b = self.bounds;
    CGFloat k = MAX(1.0, MIN(3.0, b.size.width / 880.0));  // the launcher splash is 880 pt wide
    [CATransaction begin]; [CATransaction setDisableActions:YES];
    self.bg.frame = b; self.shade.frame = b;
    CGFloat m = 44 * k;
    self.logo.frame = NSMakeRect(m, b.size.height - 40 * k - 170 * k, 100 * k, 170 * k);
    self.status.font = [NSFont systemFontOfSize:17 * k weight:NSFontWeightSemibold];
    self.status.frame = NSMakeRect(m, 70 * k, b.size.width - 2 * m, 24 * k * 1.25);
    self.detail.font = [NSFont monospacedDigitSystemFontOfSize:11.5 * k weight:NSFontWeightRegular];
    self.detail.frame = NSMakeRect(m, 24 * k, b.size.width - 2 * m, 16 * k * 1.25);
    self.track.frame = NSMakeRect(m, 52 * k, b.size.width - 2 * m, 6 * k);
    self.track.cornerRadius = 3 * k;
    [self applyValueAnimated:NO];
    [CATransaction commit];
}

- (void)applyValueAnimated:(BOOL)anim {
    // the fill layer always has the track's full size; its x scale is the progress (survives window resizes)
    CGFloat w = self.track.bounds.size.width, h = self.track.bounds.size.height;
    self.fill.anchorPoint = CGPointMake(0, 0.5);
    self.fill.bounds = CGRectMake(0, 0, w, h);
    self.fill.position = CGPointMake(0, h / 2);
    self.sheen.frame = CGRectMake(-120, 0, 120, h);
    if (![self.sheen animationForKey:@"run"]) {
        CABasicAnimation *a = [CABasicAnimation animationWithKeyPath:@"position.x"];
        a.fromValue = @(-60); a.toValue = @(w + 60); a.duration = 1.6; a.repeatCount = HUGE_VALF;
        [self.sheen addAnimation:a forKey:@"run"];
    }
}

- (CGFloat)shownScale {
    CALayer *p = self.fill.presentationLayer ?: self.fill;
    return p.transform.m11;
}

// Slow automatic creep (a render-server animation, so it keeps moving while the main thread is blocked): 2% -> 90% in 60 s.
- (void)startCreep {
    [self applyValueAnimated:NO];
    CABasicAnimation *a = [CABasicAnimation animationWithKeyPath:@"transform.scale.x"];
    a.fromValue = @0.02; a.toValue = @0.9; a.duration = 60;
    a.timingFunction = [CAMediaTimingFunction functionWithName:kCAMediaTimingFunctionEaseOut];
    self.fill.transform = CATransform3DMakeScale(0.9, 1, 1);
    [self.fill addAnimation:a forKey:@"creep"];
    self.value = 0.02;
}

- (void)setReal:(double)p {
    if (p < 0) return;
    CGFloat cur = [self shownScale];
    CGFloat to = MAX(0.02, MIN(1.0, p));
    if (to <= cur + 0.001) return;  // never backwards
    [self.fill removeAnimationForKey:@"creep"];
    CABasicAnimation *a = [CABasicAnimation animationWithKeyPath:@"transform.scale.x"];
    a.fromValue = @(cur); a.toValue = @(to); a.duration = 0.5;
    self.fill.transform = CATransform3DMakeScale(to, 1, 1);
    [self.fill addAnimation:a forKey:@"real"];
    self.value = p;
}
@end

// ---------------------------------------------------------------------------------------------------------------------
static CS2LoadView *gView;
static NSString *gPendingStatus = @"Starting Cities: Skylines II…";
static BOOL gWanted, gDisabled, gAttachPolling;
static double gShownAt;

static NSWindow *GameWindow(void) {
    for (NSWindow *w in NSApp.windows)
        if (w.contentView && w.frame.size.width > 400 && ![NSStringFromClass(w.class) hasPrefix:@"TUI"]
            && ![NSStringFromClass(w.class) hasPrefix:@"NSToolbar"]) return w;
    return nil;
}

static void TryAttach(void) {
    if (!gWanted || gView) return;
    NSWindow *w = GameWindow();
    if (!w) {
        if (!gAttachPolling) {
            gAttachPolling = YES;
            [NSTimer scheduledTimerWithTimeInterval:0.02 repeats:YES block:^(NSTimer *t) {
                if (!gWanted || gView) { gAttachPolling = NO; [t invalidate]; return; }
                if (GameWindow()) { gAttachPolling = NO; [t invalidate]; TryAttach(); }
            }];
        }
        return;
    }
    gView = [[CS2LoadView alloc] initWithFrame:w.contentView.bounds];
    gView.status.stringValue = gPendingStatus;
    [w.contentView addSubview:gView positioned:NSWindowAbove relativeTo:nil];
    [gView startCreep];
    gShownAt = CACurrentMediaTime();
    fprintf(stderr, "[cs2-loadscreen] shown (%s)\n", gPendingStatus.UTF8String);
}


// ---------------------------------------------------------------------------------------------------------------------
// The blank white 500x500 window at the screen's bottom-left corner. macOS creates a TUINSWindow (TextInputUI's helper
// window) at Cocoa origin (0,0) = bottom-left when the game's window enters its fullscreen Space; during that transition it
// flashed over the black screen. Make it fully transparent the moment it is created (and sweep for it), then give it back
// to the system after the boot (an input method's candidate list is drawn in such a window).
static BOOL IsTUI(NSWindow *w) { return [NSStringFromClass(w.class) hasPrefix:@"TUI"]; }
static void QuietTUI(NSWindow *w) {
    if (!w || !IsTUI(w) || w.alphaValue == 0) return;
    w.alphaValue = 0; w.ignoresMouseEvents = YES;
    fprintf(stderr, "[cs2-loadscreen] made %s (%.0fx%.0f at %.0f,%.0f) transparent\n", NSStringFromClass(w.class).UTF8String,
            w.frame.size.width, w.frame.size.height, w.frame.origin.x, w.frame.origin.y);
}
static void InstallTUIGuard(void) {
    static BOOL done; if (done) return; done = YES;
    Method m = class_getInstanceMethod(NSWindow.class, @selector(initWithContentRect:styleMask:backing:defer:));
    if (m) {
        typedef id (*Init)(id, SEL, NSRect, NSWindowStyleMask, NSBackingStoreType, BOOL);
        static Init orig; orig = (Init)method_getImplementation(m);
        method_setImplementation(m, imp_implementationWithBlock(^id(id self_, NSRect r, NSWindowStyleMask st, NSBackingStoreType b, BOOL d) {
            id w = orig(self_, @selector(initWithContentRect:styleMask:backing:defer:), r, st, b, d);
            if ([w isKindOfClass:NSWindow.class]) QuietTUI(w);
            return w;
        }));
    }
    dispatch_async(dispatch_get_main_queue(), ^{
        NSTimer *t = [NSTimer timerWithTimeInterval:0.01 repeats:YES block:^(NSTimer *tm) { for (NSWindow *w in NSApp.windows) QuietTUI(w); }];
        [NSRunLoop.mainRunLoop addTimer:t forMode:NSRunLoopCommonModes];
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 25 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{
            [t invalidate];
            for (NSWindow *w in NSApp.windows) if (IsTUI(w) && w.alphaValue == 0) w.alphaValue = 1;
        });
    });
}

extern "C" {

void CS2LS_Show(const char *status) {
    if (getenv("CS2_NO_LOADSCREEN")) { gDisabled = YES; return; }
    InstallTUIGuard();
    NSString *s = status ? [NSString stringWithUTF8String:status] : nil;
    dispatch_async(dispatch_get_main_queue(), ^{
        if (s) gPendingStatus = s;
        if (gView) {  // already up: a new load started while it was fading out -> bring it back
            [gView.layer removeAnimationForKey:@"fade"]; gView.alphaValue = 1; gWanted = YES;
            if (s) gView.status.stringValue = s;
            return;
        }
        gWanted = YES; TryAttach();
    });
}

void CS2LS_Set(const char *status, float progress) {
    if (gDisabled) return;
    NSString *s = status ? [NSString stringWithUTF8String:status] : nil;
    dispatch_async(dispatch_get_main_queue(), ^{
        if (!gView) { if (s) gPendingStatus = s; return; }
        if (s && ![gView.status.stringValue isEqualToString:s]) gView.status.stringValue = s;
        [gView setReal:progress];
    });
}

void CS2LS_Hide(void) {
    if (gDisabled) return;
    dispatch_async(dispatch_get_main_queue(), ^{
        gWanted = NO;
        CS2LoadView *v = gView;
        if (!v) return;
        fprintf(stderr, "[cs2-loadscreen] hide after %.1f s\n", CACurrentMediaTime() - gShownAt);
        [NSAnimationContext runAnimationGroup:^(NSAnimationContext *c) { c.duration = 0.5; v.animator.alphaValue = 0; }
                            completionHandler:^{
            if (gView == v && !gWanted) { [v removeFromSuperview]; gView = nil; }
        }];
    });
}

int CS2LS_IsVisible(void) { return gView != nil && gWanted; }

}

// Pixel size of the area a fullscreen window gets: the panel minus the notch strip. Main thread.
extern "C" __attribute__((visibility("default"))) void CS2_SafeSize(int *w, int *h) {
    // the screen the game window is on (NSScreen.mainScreen is the screen of the active app's key window: with the game
    // on an external screen and another app active it was the built-in panel, and the output got the wrong shape)
    NSScreen *s = nil;
    for (NSWindow *x in NSApp.windows) if (x.isVisible && x.frame.size.width > 400 && x.screen) { s = x.screen; break; }
    if (!s) s = NSScreen.mainScreen;
    CGFloat k = s.backingScaleFactor, top = 0;
    if (@available(macOS 12.0, *)) top = s.safeAreaInsets.top;
    *w = (int)llround(s.frame.size.width * k);
    *h = (int)llround((s.frame.size.height - top) * k);
}
