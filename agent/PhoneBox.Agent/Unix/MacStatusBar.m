#import <AppKit/AppKit.h>
#import <Carbon/Carbon.h>
#import <CoreFoundation/CoreFoundation.h>
#import <CoreGraphics/CoreGraphics.h>
#import <Foundation/Foundation.h>
#import <IOKit/pwr_mgt/IOPMLib.h>
#import <QuartzCore/QuartzCore.h>
#import <dlfcn.h>

typedef void (*PBActionCallback)(int actionId);
typedef void (*PBPopoverOpenCallback)(void);
typedef void (*PBSimpleCallback)(void);

enum { PBActionCount = 15 };

typedef struct {
    const char *label;
    const char *symbol;
    const char *fallbackSymbol;
} PBActionSpec;

static const PBActionSpec kActionSpecs[PBActionCount] = {
    { "Monitor",                  "display",              "tv" },
    { "Power Saving\nMode",       "bolt.fill",            "bolt" },
    { "Don't sleep\nwhen closed", "cup.and.saucer.fill",  "moon.zzz.fill" },
    { "Dark Mode",                "circle.lefthalf.filled","circle.righthalf.fill" },
    { "Lock Screen",              "lock.display",         "lock.fill" },
    { "Keep Screen\nOn",          "sun.max.fill",         "eye.fill" },
    { "Screen Saver",             "play.display",         "play.rectangle.fill" },
    { "Clean Screen",             "sparkles.tv",          "sparkles" },
    { "Clean\nKeyboard",          "keyboard",             "keyboard.fill" },
    { "Hide Desktop\nFiles",      "eye.fill",             "eye" },
    { "Hide Dock",                "dock.rectangle",       "rectangle.bottomthird.inset.filled" },
    { "Hide Notch",               "laptopcomputer",       "rectangle.topthird.inset.filled" },
    { "Auto Hide\nMenuBar",       "menubar.rectangle",    "macwindow" },
    { "Empty Trash",              "trash",                "trash.fill" },
    { "Lock Dock",                "lock.rectangle",       "lock.fill" },
};

static NSImage *pbSymbolImage(NSString *primary, NSString *fallback, CGFloat pointSize, NSFontWeight weight) {
    NSImageSymbolConfiguration *cfg = [NSImageSymbolConfiguration configurationWithPointSize:pointSize weight:weight];
    NSImage *img = nil;
    if (primary.length > 0) img = [NSImage imageWithSystemSymbolName:primary accessibilityDescription:nil];
    if (!img && fallback.length > 0) img = [NSImage imageWithSystemSymbolName:fallback accessibilityDescription:nil];
    if (img && cfg) img = [img imageWithSymbolConfiguration:cfg];
    return img;
}

static BOOL pbIsDarkAppearance(NSAppearance *appearance) {
    NSAppearanceName best = [appearance bestMatchFromAppearancesWithNames:@[
        NSAppearanceNameDarkAqua, NSAppearanceNameVibrantDark,
        NSAppearanceNameAqua, NSAppearanceNameVibrantLight
    ]];
    return [best isEqualToString:NSAppearanceNameDarkAqua] || [best isEqualToString:NSAppearanceNameVibrantDark];
}

static NSString *pbOptStr(const char *s) {
    return (s && s[0] != '\0') ? [NSString stringWithUTF8String:s] : @"";
}

static NSString *pbFmtW(double w) {
    if (!isfinite(w)) return @"—";
    double a = fabs(w);
    return a >= 100.0 ? [NSString stringWithFormat:@"%.0fW", a] : [NSString stringWithFormat:@"%.1fW", a];
}

static NSString *pbFmtSignedW(double w) {
    if (!isfinite(w) || fabs(w) < 0.05) return @"0.0W";
    NSString *sign = w > 0 ? @"+" : @"-";
    double a = fabs(w);
    return a >= 100.0 ? [NSString stringWithFormat:@"%@%.0fW", sign, a] : [NSString stringWithFormat:@"%@%.1fW", sign, a];
}

static NSString *pbFmtBytes(unsigned long long bytes) {
    if (bytes < 1024ULL) return [NSString stringWithFormat:@"%lluB", bytes];
    double kb = (double)bytes / 1024.0;
    if (kb < 1024.0) return [NSString stringWithFormat:@"%.0fK", kb];
    double mb = kb / 1024.0;
    if (mb < 1024.0) return [NSString stringWithFormat:@"%.0fM", mb];
    double gb = mb / 1024.0;
    return gb < 10.0 ? [NSString stringWithFormat:@"%.1fG", gb] : [NSString stringWithFormat:@"%.0fG", gb];
}

// ============================================================================
// Subtle Liquid Glass Card helper (NSGlassEffectView on macOS 26/27 or CALayer)
// ============================================================================
@interface PBGlassCard : NSView
@property (nonatomic, assign) CGFloat radius;
@end

@implementation PBGlassCard
- (instancetype)initWithFrame:(NSRect)frame radius:(CGFloat)radius {
    self = [super initWithFrame:frame];
    if (self) {
        _radius = radius;
        self.wantsLayer = YES;
        self.layer.cornerRadius = radius;
        self.layer.masksToBounds = YES;
        self.layer.borderWidth = 0.75;
        [self refreshStyle];
    }
    return self;
}

- (void)viewDidChangeEffectiveAppearance {
    [super viewDidChangeEffectiveAppearance];
    [self refreshStyle];
}

- (void)refreshStyle {
    BOOL dark = pbIsDarkAppearance(self.effectiveAppearance);
    if (dark) {
        self.layer.backgroundColor = [NSColor colorWithWhite:1.0 alpha:0.065].CGColor;
        self.layer.borderColor = [NSColor colorWithWhite:1.0 alpha:0.13].CGColor;
    } else {
        self.layer.backgroundColor = [NSColor colorWithWhite:0.0 alpha:0.045].CGColor;
        self.layer.borderColor = [NSColor colorWithWhite:0.0 alpha:0.09].CGColor;
    }
}
@end

// ============================================================================
// Compact 2-line macOS menu bar stats view (Net Up/Down, SSD, MEM, CPU, PWR)
// ============================================================================
@interface PBStatusBarView : NSView
@property (nonatomic, assign) BOOL showStats;
@property (nonatomic, assign) BOOL phoneConnected;
@property (nonatomic, copy) NSString *netUp;
@property (nonatomic, copy) NSString *netDown;
@property (nonatomic, copy) NSString *ssdPct;
@property (nonatomic, copy) NSString *memPct;
@property (nonatomic, copy) NSString *cpuPct;
@property (nonatomic, copy) NSString *powerVal;
@property (nonatomic, copy) NSString *powerLabel;
@property (nonatomic, assign) BOOL isCharging;
- (CGFloat)preferredWidth;
@end

@implementation PBStatusBarView {
    NSFont *_netFont;
    NSFont *_valFont;
    NSFont *_lblFont;
    NSImage *_fallbackIcon;
}

- (instancetype)initWithFrame:(NSRect)frame {
    self = [super initWithFrame:frame];
    if (self) {
        _netFont = [NSFont monospacedDigitSystemFontOfSize:9.0 weight:NSFontWeightMedium];
        _valFont = [NSFont monospacedDigitSystemFontOfSize:10.0 weight:NSFontWeightSemibold];
        _lblFont = [NSFont systemFontOfSize:7.5 weight:NSFontWeightMedium];
        _fallbackIcon = pbSymbolImage(@"iphone", nil, 14.0, NSFontWeightRegular);
        [_fallbackIcon setTemplate:YES];
    }
    return self;
}

- (NSView *)hitTest:(NSPoint)point {
    return nil;
}

- (BOOL)hasAnyMetric {
    return _showStats && (_netUp.length > 0 || _netDown.length > 0 || _ssdPct.length > 0
                          || _memPct.length > 0 || _cpuPct.length > 0 || _powerVal.length > 0);
}

- (CGFloat)preferredWidth {
    if (![self hasAnyMetric]) return 28.0;
    CGFloat w = 12.0; // left padding + tiny status dot
    if (_netUp.length > 0 || _netDown.length > 0) w += 64.0;
    if (_ssdPct.length > 0) w += 36.0;
    if (_memPct.length > 0) w += 36.0;
    if (_cpuPct.length > 0) w += 36.0;
    if (_powerVal.length > 0) w += 42.0;
    w += 4.0;
    return w;
}

- (void)drawRect:(NSRect)dirtyRect {
    [super drawRect:dirtyRect];
    NSRect bounds = self.bounds;

    if (![self hasAnyMetric]) {
        if (_fallbackIcon) {
            NSSize sz = _fallbackIcon.size;
            NSRect r = NSMakeRect(round((bounds.size.width - sz.width) * 0.5),
                                  round((bounds.size.height - sz.height) * 0.5),
                                  sz.width, sz.height);
            [_fallbackIcon drawInRect:r fromRect:NSZeroRect operation:NSCompositingOperationSourceOver fraction:1.0];
        }
        return;
    }

    NSColor *primary = [NSColor labelColor];
    NSColor *secondary = [[NSColor labelColor] colorWithAlphaComponent:0.70];
    NSColor *arrowColor = [[NSColor labelColor] colorWithAlphaComponent:0.62];

    // Tiny phone connection status dot on the left edge
    __block CGFloat x = 4.0;
    CGFloat dotD = 4.5;
    NSRect dotRect = NSMakeRect(x, round((bounds.size.height - dotD) * 0.5), dotD, dotD);
    NSColor *dotColor = _phoneConnected
        ? [NSColor colorWithSRGBRed:0.19 green:0.82 blue:0.35 alpha:0.95]
        : [[NSColor labelColor] colorWithAlphaComponent:0.28];
    [dotColor setFill];
    [[NSBezierPath bezierPathWithOvalInRect:dotRect] fill];
    x += 8.0;

    CGFloat h = bounds.size.height;
    CGFloat topY = floor(h * 0.5) + 0.5;
    CGFloat botY = floor(h * 0.5) - 10.5;

    // 1. Network Up / Down stacked column
    if (_netUp.length > 0 || _netDown.length > 0) {
        CGFloat colW = 60.0;
        NSMutableParagraphStyle *rightAlign = [[NSMutableParagraphStyle alloc] init];
        rightAlign.alignment = NSTextAlignmentRight;
        rightAlign.lineBreakMode = NSLineBreakByClipping;

        NSDictionary *arrowAttr = @{ NSFontAttributeName: _netFont, NSForegroundColorAttributeName: arrowColor };
        NSDictionary *valAttr = @{ NSFontAttributeName: _netFont, NSForegroundColorAttributeName: primary, NSParagraphStyleAttributeName: rightAlign };

        if (_netUp.length > 0) {
            [@"↑" drawAtPoint:NSMakePoint(x, topY) withAttributes:arrowAttr];
            [_netUp drawInRect:NSMakeRect(x + 8.0, topY, colW - 8.0, 11.0) withAttributes:valAttr];
        }
        if (_netDown.length > 0) {
            [@"↓" drawAtPoint:NSMakePoint(x, botY) withAttributes:arrowAttr];
            [_netDown drawInRect:NSMakeRect(x + 8.0, botY, colW - 8.0, 11.0) withAttributes:valAttr];
        }
        x += colW + 4.0;
    }

    NSMutableParagraphStyle *centerAlign = [[NSMutableParagraphStyle alloc] init];
    centerAlign.alignment = NSTextAlignmentCenter;
    centerAlign.lineBreakMode = NSLineBreakByClipping;

    NSDictionary *pctAttr = @{ NSFontAttributeName: _valFont, NSForegroundColorAttributeName: primary, NSParagraphStyleAttributeName: centerAlign };
    NSDictionary *lblAttr = @{ NSFontAttributeName: _lblFont, NSForegroundColorAttributeName: secondary, NSParagraphStyleAttributeName: centerAlign };

    void (^drawCol)(NSString *, NSString *, CGFloat, NSDictionary *, NSDictionary *) =
        ^(NSString *val, NSString *lbl, CGFloat colW, NSDictionary *vAttr, NSDictionary *lAttr) {
        if (val.length == 0) return;
        [val drawInRect:NSMakeRect(x, topY - 0.5, colW, 12.0) withAttributes:vAttr];
        [lbl drawInRect:NSMakeRect(x, botY + 1.0, colW, 10.0) withAttributes:lAttr];
        x += colW + 2.0;
    };

    drawCol(_ssdPct, @"SSD", 34.0, pctAttr, lblAttr);
    drawCol(_memPct, @"MEM", 34.0, pctAttr, lblAttr);
    drawCol(_cpuPct, @"CPU", 34.0, pctAttr, lblAttr);

    if (_powerVal.length > 0) {
        NSString *pLbl = _powerLabel.length > 0 ? _powerLabel : @"PWR";
        if (_isCharging) {
            NSColor *chgColor = [NSColor colorWithSRGBRed:0.20 green:0.84 blue:0.42 alpha:1.0];
            NSDictionary *chgLblAttr = @{ NSFontAttributeName: _lblFont, NSForegroundColorAttributeName: chgColor, NSParagraphStyleAttributeName: centerAlign };
            drawCol(_powerVal, [NSString stringWithFormat:@"⚡%@", pLbl], 40.0, pctAttr, chgLblAttr);
        } else {
            drawCol(_powerVal, pLbl, 40.0, pctAttr, lblAttr);
        }
    }
}

@end

// ============================================================================
// Clickable Power Summary Footer Bar on the Controls Tab
// ============================================================================
@interface PBClickableFooterBar : PBGlassCard
@property (nonatomic, copy) void (^onClick)(void);
@property (nonatomic, strong) NSImageView *boltIcon;
@property (nonatomic, strong) NSTextField *textLabel;
@property (nonatomic, strong) NSTextField *ctaLabel;
@end

@implementation PBClickableFooterBar {
    NSTrackingArea *_tracking;
    BOOL _hovered;
}

- (instancetype)initWithFrame:(NSRect)frame {
    self = [super initWithFrame:frame radius:12.0];
    if (self) {
        _boltIcon = [[NSImageView alloc] initWithFrame:NSMakeRect(10.0, 8.0, 16.0, 16.0)];
        _boltIcon.image = pbSymbolImage(@"bolt.fill", @"bolt", 12.5, NSFontWeightSemibold);
        _boltIcon.contentTintColor = [NSColor systemCyanColor];
        [self addSubview:_boltIcon];

        _textLabel = [NSTextField labelWithString:@"Loading Mac power telemetry…"];
        _textLabel.frame = NSMakeRect(30.0, 8.0, frame.size.width - 96.0, 16.0);
        _textLabel.font = [NSFont monospacedDigitSystemFontOfSize:11.0 weight:NSFontWeightMedium];
        _textLabel.textColor = [NSColor labelColor];
        _textLabel.lineBreakMode = NSLineBreakByTruncatingTail;
        [self addSubview:_textLabel];

        _ctaLabel = [NSTextField labelWithString:@"Power ›"];
        _ctaLabel.frame = NSMakeRect(frame.size.width - 62.0, 8.0, 52.0, 16.0);
        _ctaLabel.alignment = NSTextAlignmentRight;
        _ctaLabel.font = [NSFont systemFontOfSize:11.0 weight:NSFontWeightSemibold];
        _ctaLabel.textColor = [NSColor systemBlueColor];
        [self addSubview:_ctaLabel];
    }
    return self;
}

- (void)updateTrackingAreas {
    [super updateTrackingAreas];
    if (_tracking) [self removeTrackingArea:_tracking];
    _tracking = [[NSTrackingArea alloc] initWithRect:self.bounds
                                             options:(NSTrackingMouseEnteredAndExited | NSTrackingActiveAlways)
                                               owner:self
                                            userInfo:nil];
    [self addTrackingArea:_tracking];
}

- (void)refreshStyle {
    [super refreshStyle];
    if (_hovered) {
        BOOL dark = pbIsDarkAppearance(self.effectiveAppearance);
        self.layer.backgroundColor = [NSColor colorWithWhite:(dark ? 1.0 : 0.0) alpha:(dark ? 0.12 : 0.08)].CGColor;
    }
}

- (void)mouseEntered:(NSEvent *)event { _hovered = YES; [self refreshStyle]; }
- (void)mouseExited:(NSEvent *)event  { _hovered = NO;  [self refreshStyle]; }
- (void)mouseUp:(NSEvent *)event {
    NSPoint p = [self convertPoint:event.locationInWindow fromView:nil];
    if (NSPointInRect(p, self.bounds) && self.onClick) self.onClick();
}
@end

// ============================================================================
// Native CoreGraphics Live Power Sparkline Chart (zero WebKit / zero CPU idle)
// ============================================================================
@interface PBPowerSparklineView : NSView
@property (nonatomic, copy) NSArray<NSNumber *> *samples;
@property (nonatomic, assign) BOOL isCharging;
@end

@implementation PBPowerSparklineView
- (void)drawRect:(NSRect)dirtyRect {
    [super drawRect:dirtyRect];
    NSRect b = self.bounds;
    BOOL dark = pbIsDarkAppearance(self.effectiveAppearance);

    NSColor *accent = _isCharging
        ? [NSColor colorWithSRGBRed:0.20 green:0.84 blue:0.46 alpha:1.0]
        : [NSColor colorWithSRGBRed:0.22 green:0.74 blue:0.97 alpha:1.0];

    // Subtle baseline grid
    NSColor *gridColor = [NSColor colorWithWhite:(dark ? 1.0 : 0.0) alpha:0.08];
    [gridColor setStroke];
    NSBezierPath *midLine = [NSBezierPath bezierPath];
    [midLine moveToPoint:NSMakePoint(4, floor(b.size.height * 0.5) + 0.5)];
    [midLine lineToPoint:NSMakePoint(b.size.width - 4, floor(b.size.height * 0.5) + 0.5)];
    midLine.lineWidth = 0.75;
    [midLine stroke];

    NSUInteger n = _samples.count;
    if (n < 2) {
        NSDictionary *attr = @{
            NSFontAttributeName: [NSFont systemFontOfSize:10.0 weight:NSFontWeightRegular],
            NSForegroundColorAttributeName: [NSColor tertiaryLabelColor],
        };
        [@"Collecting live wattage…" drawAtPoint:NSMakePoint(8, floor(b.size.height * 0.5) - 6) withAttributes:attr];
        return;
    }

    double minV = 1e9, maxV = 0.0;
    for (NSNumber *num in _samples) {
        double v = MAX(0.0, num.doubleValue);
        if (v < minV) minV = v;
        if (v > maxV) maxV = v;
    }
    double ceilV = MAX(maxV * 1.15, 5.0);
    double floorV = 0.0;
    double span = MAX(ceilV - floorV, 1.0);

    CGFloat padL = 4.0, padR = 4.0, padT = 12.0, padB = 4.0;
    CGFloat w = b.size.width - padL - padR;
    CGFloat h = b.size.height - padT - padB;
    CGFloat stepX = w / (CGFloat)(n - 1);

    NSBezierPath *line = [NSBezierPath bezierPath];
    NSBezierPath *fill = [NSBezierPath bezierPath];

    for (NSUInteger i = 0; i < n; i++) {
        double v = MAX(0.0, _samples[i].doubleValue);
        CGFloat px = padL + (CGFloat)i * stepX;
        CGFloat py = padB + (CGFloat)((v - floorV) / span) * h;
        if (i == 0) {
            [line moveToPoint:NSMakePoint(px, py)];
            [fill moveToPoint:NSMakePoint(px, padB)];
            [fill lineToPoint:NSMakePoint(px, py)];
        } else {
            [line lineToPoint:NSMakePoint(px, py)];
            [fill lineToPoint:NSMakePoint(px, py)];
        }
    }
    [fill lineToPoint:NSMakePoint(padL + w, padB)];
    [fill closePath];

    NSGradient *grad = [[NSGradient alloc] initWithStartingColor:[accent colorWithAlphaComponent:0.28]
                                                     endingColor:[accent colorWithAlphaComponent:0.01]];
    [grad drawInBezierPath:fill angle:270.0];

    [accent setStroke];
    line.lineWidth = 1.75;
    line.lineJoinStyle = NSLineJoinStyleRound;
    line.lineCapStyle = NSLineCapStyleRound;
    [line stroke];

    // Live endpoint dot
    double lastV = MAX(0.0, _samples[n - 1].doubleValue);
    CGFloat ex = padL + w;
    CGFloat ey = padB + (CGFloat)((lastV - floorV) / span) * h;
    [accent setFill];
    [[NSBezierPath bezierPathWithOvalInRect:NSMakeRect(ex - 2.5, ey - 2.5, 5.0, 5.0)] fill];

    // Peak label in top-right corner
    NSMutableParagraphStyle *ra = [[NSMutableParagraphStyle alloc] init];
    ra.alignment = NSTextAlignmentRight;
    NSDictionary *peakAttr = @{
        NSFontAttributeName: [NSFont monospacedDigitSystemFontOfSize:9.0 weight:NSFontWeightMedium],
        NSForegroundColorAttributeName: [NSColor tertiaryLabelColor],
        NSParagraphStyleAttributeName: ra,
    };
    NSString *peakStr = [NSString stringWithFormat:@"Peak %@", pbFmtW(maxV)];
    [peakStr drawInRect:NSMakeRect(padL, b.size.height - 13.0, w, 12.0) withAttributes:peakAttr];
}
@end

// ============================================================================
// Native CoreGraphics Live Power Flow Diagram (Adapter -> System -> Battery)
// ============================================================================
@interface PBPowerFlowView : PBGlassCard
@property (nonatomic, assign) BOOL externalConnected;
@property (nonatomic, assign) BOOL isCharging;
@property (nonatomic, assign) BOOL fullyCharged;
@property (nonatomic, assign) double adapterDrawW;
@property (nonatomic, assign) double systemLoadW;
@property (nonatomic, assign) double batteryPowerW;
@property (nonatomic, assign) double efficiencyLossW;
@property (nonatomic, assign) double screenPowerW;
@property (nonatomic, assign) BOOL screenAvail;
@property (nonatomic, assign) double socPowerW;
@property (nonatomic, assign) BOOL socAvail;
@property (nonatomic, assign) int batteryPct;
@end

@implementation PBPowerFlowView
- (void)drawRect:(NSRect)dirtyRect {
    [super drawRect:dirtyRect];
    NSRect b = self.bounds;
    BOOL dark = pbIsDarkAppearance(self.effectiveAppearance);

    CGFloat padX = 12.0;
    CGFloat boxH = 54.0;
    CGFloat boxY = floor((b.size.height - boxH) * 0.5);
    CGFloat leftW = 104.0;
    CGFloat midW = 148.0;
    CGFloat rightW = 104.0;
    CGFloat totalBoxW = leftW + midW + rightW;
    CGFloat gap = (b.size.width - padX * 2.0 - totalBoxW) * 0.5;
    if (gap < 14.0) gap = 14.0;

    NSRect adapterRect = NSMakeRect(padX, boxY, leftW, boxH);
    NSRect systemRect  = NSMakeRect(NSMaxX(adapterRect) + gap, boxY, midW, boxH);
    NSRect batteryRect = NSMakeRect(NSMaxX(systemRect) + gap, boxY, rightW, boxH);

    NSColor *amber = [NSColor colorWithSRGBRed:0.98 green:0.72 blue:0.18 alpha:1.0];
    NSColor *cyan  = [NSColor colorWithSRGBRed:0.22 green:0.74 blue:0.97 alpha:1.0];
    NSColor *green = [NSColor colorWithSRGBRed:0.20 green:0.84 blue:0.46 alpha:1.0];
    NSColor *blue  = [NSColor colorWithSRGBRed:0.32 green:0.58 blue:0.98 alpha:1.0];
    NSColor *muted = [NSColor colorWithWhite:(dark ? 1.0 : 0.0) alpha:0.22];

    NSColor *adColor = _externalConnected ? amber : muted;
    NSColor *batColor = _isCharging ? green : (_externalConnected && _fullyCharged ? green : blue);

    NSMutableParagraphStyle *center = [[NSMutableParagraphStyle alloc] init];
    center.alignment = NSTextAlignmentCenter;
    center.lineBreakMode = NSLineBreakByTruncatingTail;

    void (^drawNode)(NSRect, NSColor *, BOOL, NSString *, NSString *, NSString *) =
        ^(NSRect r, NSColor *accent, BOOL active, NSString *title, NSString *val, NSString *sub) {
        NSBezierPath *pill = [NSBezierPath bezierPathWithRoundedRect:r xRadius:11.0 yRadius:11.0];
        NSColor *bg = active
            ? [accent colorWithAlphaComponent:(dark ? 0.14 : 0.10)]
            : [NSColor colorWithWhite:(dark ? 1.0 : 0.0) alpha:0.035];
        NSColor *border = active
            ? [accent colorWithAlphaComponent:(dark ? 0.40 : 0.35)]
            : [NSColor colorWithWhite:(dark ? 1.0 : 0.0) alpha:0.10];
        [bg setFill];
        [pill fill];
        [border setStroke];
        pill.lineWidth = 1.0;
        [pill stroke];

        NSDictionary *tAttr = @{
            NSFontAttributeName: [NSFont systemFontOfSize:9.5 weight:NSFontWeightSemibold],
            NSForegroundColorAttributeName: active ? accent : [NSColor tertiaryLabelColor],
            NSParagraphStyleAttributeName: center,
        };
        NSDictionary *vAttr = @{
            NSFontAttributeName: [NSFont monospacedDigitSystemFontOfSize:14.0 weight:NSFontWeightBold],
            NSForegroundColorAttributeName: active ? [NSColor labelColor] : [NSColor tertiaryLabelColor],
            NSParagraphStyleAttributeName: center,
        };
        NSDictionary *sAttr = @{
            NSFontAttributeName: [NSFont monospacedDigitSystemFontOfSize:8.8 weight:NSFontWeightRegular],
            NSForegroundColorAttributeName: [NSColor secondaryLabelColor],
            NSParagraphStyleAttributeName: center,
        };
        [title drawInRect:NSMakeRect(r.origin.x + 4, NSMaxY(r) - 16.0, r.size.width - 8, 12.0) withAttributes:tAttr];
        [val   drawInRect:NSMakeRect(r.origin.x + 4, NSMaxY(r) - 36.0, r.size.width - 8, 18.0) withAttributes:vAttr];
        if (sub.length > 0) {
            [sub drawInRect:NSMakeRect(r.origin.x + 3, r.origin.y + 4.0, r.size.width - 6, 12.0) withAttributes:sAttr];
        }
    };

    // Draw directional flow arrow between two boxes
    void (^drawLink)(CGFloat, CGFloat, CGFloat, NSColor *, BOOL, BOOL, NSString *) =
        ^(CGFloat x1, CGFloat x2, CGFloat midY, NSColor *col, BOOL active, BOOL leftToRight, NSString *subLbl) {
        NSColor *strokeCol = active ? [col colorWithAlphaComponent:0.80] : muted;
        [strokeCol setStroke];
        NSBezierPath *p = [NSBezierPath bezierPath];
        [p moveToPoint:NSMakePoint(x1 + 3.0, midY)];
        [p lineToPoint:NSMakePoint(x2 - 3.0, midY)];
        p.lineWidth = active ? 2.0 : 1.0;
        if (!active) {
            CGFloat dash[2] = { 2.5, 2.5 };
            [p setLineDash:dash count:2 phase:0];
        }
        [p stroke];

        if (active) {
            CGFloat tipX = leftToRight ? (x2 - 3.0) : (x1 + 3.0);
            CGFloat dir = leftToRight ? -1.0 : 1.0;
            NSBezierPath *head = [NSBezierPath bezierPath];
            [head moveToPoint:NSMakePoint(tipX + dir * 5.0, midY + 3.5)];
            [head lineToPoint:NSMakePoint(tipX, midY)];
            [head lineToPoint:NSMakePoint(tipX + dir * 5.0, midY - 3.5)];
            head.lineWidth = 1.75;
            head.lineCapStyle = NSLineCapStyleRound;
            head.lineJoinStyle = NSLineJoinStyleRound;
            [head stroke];
        }
        if (subLbl.length > 0) {
            NSDictionary *la = @{
                NSFontAttributeName: [NSFont monospacedDigitSystemFontOfSize:8.0 weight:NSFontWeightMedium],
                NSForegroundColorAttributeName: [NSColor secondaryLabelColor],
                NSParagraphStyleAttributeName: center,
            };
            [subLbl drawInRect:NSMakeRect(x1 - 4.0, midY - 16.0, (x2 - x1) + 8.0, 12.0) withAttributes:la];
        }
    };

    CGFloat midY = NSMidY(systemRect);

    // Adapter -> System link
    NSString *lossSub = (_externalConnected && _efficiencyLossW >= 0.05)
        ? [NSString stringWithFormat:@"-%.1fW", _efficiencyLossW]
        : @"";
    drawLink(NSMaxX(adapterRect), NSMinX(systemRect), midY, amber, _externalConnected, YES, lossSub);

    // System <-> Battery link
    BOOL batFlowActive = _isCharging || (!_externalConnected) || (fabs(_batteryPowerW) >= 0.1);
    BOOL batToRight = _isCharging || (_batteryPowerW > 0.05);
    drawLink(NSMaxX(systemRect), NSMinX(batteryRect), midY, batColor, batFlowActive, batToRight, @"");

    // 3 Nodes
    NSString *adVal = _externalConnected ? pbFmtW(_adapterDrawW) : @"Off";
    NSString *adSub = _externalConnected ? @"AC Input" : @"Unplugged";
    drawNode(adapterRect, adColor, _externalConnected, @"ADAPTER", adVal, adSub);

    NSMutableArray<NSString *> *sysParts = [NSMutableArray array];
    if (_screenAvail) [sysParts addObject:[NSString stringWithFormat:@"Disp %@", pbFmtW(_screenPowerW)]];
    else [sysParts addObject:@"Disp N/A"];
    if (_socAvail) [sysParts addObject:[NSString stringWithFormat:@"SoC %@", pbFmtW(_socPowerW)]];
    NSString *sysSub = [sysParts componentsJoinedByString:@" · "];
    drawNode(systemRect, cyan, YES, @"SYSTEM LOAD", pbFmtW(_systemLoadW), sysSub);

    NSString *batSub = _isCharging ? [NSString stringWithFormat:@"Charging · %d%%", _batteryPct]
        : (_externalConnected && _fullyCharged ? [NSString stringWithFormat:@"Full · %d%%", _batteryPct]
        : [NSString stringWithFormat:@"Battery · %d%%", _batteryPct]);
    drawNode(batteryRect, batColor, YES, @"BATTERY", pbFmtSignedW(_batteryPowerW), batSub);
}
@end

// ============================================================================
// Native Per-App Energy List View (Activity Monitor Energy Impact, on-demand)
// ============================================================================
@interface PBProcessEnergyListView : NSView
@property (nonatomic, copy) NSArray<NSDictionary *> *rows;
@property (nonatomic, assign) BOOL scanning;
@end

@implementation PBProcessEnergyListView
- (void)drawRect:(NSRect)dirtyRect {
    [super drawRect:dirtyRect];
    NSRect b = self.bounds;
    BOOL dark = pbIsDarkAppearance(self.effectiveAppearance);

    if (_rows.count == 0) {
        NSMutableParagraphStyle *center = [[NSMutableParagraphStyle alloc] init];
        center.alignment = NSTextAlignmentCenter;
        NSDictionary *attr = @{
            NSFontAttributeName: [NSFont systemFontOfSize:11.0 weight:NSFontWeightRegular],
            NSForegroundColorAttributeName: [NSColor secondaryLabelColor],
            NSParagraphStyleAttributeName: center,
        };
        NSString *msg = _scanning
            ? @"Sampling per-app energy impact (~1.5 s)…"
            : @"Click Scan to measure top energy apps (zero background polling)";
        [msg drawInRect:NSMakeRect(8, floor(b.size.height * 0.5) - 8, b.size.width - 16, 18) withAttributes:attr];
        return;
    }

    // Column headers
    NSMutableParagraphStyle *ra = [[NSMutableParagraphStyle alloc] init];
    ra.alignment = NSTextAlignmentRight;
    NSMutableParagraphStyle *la = [[NSMutableParagraphStyle alloc] init];
    la.alignment = NSTextAlignmentLeft;
    la.lineBreakMode = NSLineBreakByTruncatingTail;

    NSDictionary *hdrL = @{ NSFontAttributeName: [NSFont systemFontOfSize:9.5 weight:NSFontWeightSemibold], NSForegroundColorAttributeName: [NSColor tertiaryLabelColor], NSParagraphStyleAttributeName: la };
    NSDictionary *hdrR = @{ NSFontAttributeName: [NSFont systemFontOfSize:9.5 weight:NSFontWeightSemibold], NSForegroundColorAttributeName: [NSColor tertiaryLabelColor], NSParagraphStyleAttributeName: ra };

    CGFloat topY = b.size.height - 14.0;
    CGFloat colImpW = 46.0, colMemW = 50.0, colCpuW = 48.0;
    CGFloat colImpX = b.size.width - colImpW - 6.0;
    CGFloat colMemX = colImpX - colMemW - 6.0;
    CGFloat colCpuX = colMemX - colCpuW - 6.0;
    CGFloat nameW = MAX(80.0, colCpuX - 10.0);

    [@"App"    drawInRect:NSMakeRect(6, topY, nameW, 12) withAttributes:hdrL];
    [@"CPU"    drawInRect:NSMakeRect(colCpuX, topY, colCpuW, 12) withAttributes:hdrR];
    [@"Memory" drawInRect:NSMakeRect(colMemX, topY, colMemW, 12) withAttributes:hdrR];
    [@"Impact" drawInRect:NSMakeRect(colImpX, topY, colImpW, 12) withAttributes:hdrR];

    double maxImpact = 0.0;
    for (NSDictionary *r in _rows) {
        double imp = [r[@"impact"] doubleValue];
        if (imp > maxImpact) maxImpact = imp;
    }
    if (maxImpact <= 0.0) maxImpact = 1.0;

    NSDictionary *nameAttr = @{ NSFontAttributeName: [NSFont systemFontOfSize:11.0 weight:NSFontWeightMedium], NSForegroundColorAttributeName: [NSColor labelColor], NSParagraphStyleAttributeName: la };
    NSDictionary *numAttr  = @{ NSFontAttributeName: [NSFont monospacedDigitSystemFontOfSize:10.5 weight:NSFontWeightRegular], NSForegroundColorAttributeName: [NSColor secondaryLabelColor], NSParagraphStyleAttributeName: ra };
    NSDictionary *impAttr  = @{ NSFontAttributeName: [NSFont monospacedDigitSystemFontOfSize:10.5 weight:NSFontWeightSemibold], NSForegroundColorAttributeName: [NSColor labelColor], NSParagraphStyleAttributeName: ra };

    NSColor *barColor = [NSColor colorWithSRGBRed:0.22 green:0.56 blue:0.98 alpha:(dark ? 0.20 : 0.13)];

    CGFloat rowH = 18.0;
    CGFloat y = topY - rowH - 2.0;
    NSUInteger maxRows = MIN(_rows.count, (NSUInteger)6);
    for (NSUInteger i = 0; i < maxRows && y >= 0; i++) {
        NSDictionary *r = _rows[i];
        NSString *name = [r[@"name"] isKindOfClass:[NSString class]] ? r[@"name"] : @"—";
        double cpu = [r[@"cpuPct"] doubleValue];
        unsigned long long mem = [r[@"memoryBytes"] unsignedLongLongValue];
        double imp = [r[@"impact"] doubleValue];

        CGFloat frac = (CGFloat)MIN(1.0, MAX(0.04, imp / maxImpact));
        NSRect barRect = NSMakeRect(2.0, y + 1.0, (b.size.width - 4.0) * frac, rowH - 2.0);
        [barColor setFill];
        [[NSBezierPath bezierPathWithRoundedRect:barRect xRadius:4.5 yRadius:4.5] fill];

        [name drawInRect:NSMakeRect(6.0, y + 2.0, nameW, 14.0) withAttributes:nameAttr];
        [[NSString stringWithFormat:@"%.1f%%", cpu] drawInRect:NSMakeRect(colCpuX, y + 2.0, colCpuW, 14.0) withAttributes:numAttr];
        [pbFmtBytes(mem) drawInRect:NSMakeRect(colMemX, y + 2.0, colMemW, 14.0) withAttributes:numAttr];
        [[NSString stringWithFormat:@"%.1f", imp] drawInRect:NSMakeRect(colImpX, y + 2.0, colImpW, 14.0) withAttributes:impAttr];

        y -= rowH;
    }
}
@end

// ============================================================================
// Circular Control-Center style Quick-Action Tile
// ============================================================================
@interface PBQuickTile : NSView
@property (nonatomic, assign) int actionId;
@property (nonatomic, assign) BOOL active;
@property (nonatomic, copy) void (^onTap)(int actionId);
- (instancetype)initWithFrame:(NSRect)frame actionId:(int)actionId spec:(PBActionSpec)spec;
@end

@implementation PBQuickTile {
    NSView *_circle;
    NSView *_circleGlass;
    NSImageView *_iconView;
    NSTextField *_label;
    NSTrackingArea *_tracking;
    BOOL _hovered;
    BOOL _pressed;
    BOOL _usesNativeGlass;
    NSString *_symbol;
    NSString *_fallbackSymbol;
}

- (instancetype)initWithFrame:(NSRect)frame actionId:(int)actionId spec:(PBActionSpec)spec {
    self = [super initWithFrame:frame];
    if (self) {
        _actionId = actionId;
        _symbol = [NSString stringWithUTF8String:spec.symbol];
        _fallbackSymbol = [NSString stringWithUTF8String:spec.fallbackSymbol];

        CGFloat circleD = 50.0;
        CGFloat cx = floor((frame.size.width - circleD) * 0.5);
        CGFloat cy = frame.size.height - circleD - 2.0;

        _iconView = [[NSImageView alloc] initWithFrame:NSMakeRect(11.0, 11.0, 28.0, 28.0)];
        _iconView.imageScaling = NSImageScaleProportionallyDown;
        _iconView.imageAlignment = NSImageAlignCenter;
        _iconView.image = pbSymbolImage(_symbol, _fallbackSymbol, 19.0, NSFontWeightMedium);

#if defined(__MAC_26_0)
        if (@available(macOS 26.0, *)) {
            NSGlassEffectView *glass = [[NSGlassEffectView alloc] initWithFrame:NSMakeRect(cx, cy, circleD, circleD)];
            glass.style = NSGlassEffectViewStyleRegular;
            glass.cornerRadius = circleD * 0.5;
            if (@available(macOS 27.0, *)) {
                glass.effectIsInteractive = YES;
            }
            NSView *content = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, circleD, circleD)];
            [content addSubview:_iconView];
            glass.contentView = content;
            _circleGlass = glass;
            _circle = glass;
            _usesNativeGlass = YES;
            [self addSubview:glass];
        }
#endif
        if (!_usesNativeGlass) {
            _circle = [[NSView alloc] initWithFrame:NSMakeRect(cx, cy, circleD, circleD)];
            _circle.wantsLayer = YES;
            _circle.layer.cornerRadius = circleD * 0.5;
            _circle.layer.masksToBounds = YES;
            _circle.layer.borderWidth = 0.75;
            [_circle addSubview:_iconView];
            [self addSubview:_circle];
        }

        _label = [NSTextField wrappingLabelWithString:[NSString stringWithUTF8String:spec.label]];
        _label.frame = NSMakeRect(1.0, 0.0, frame.size.width - 2.0, 30.0);
        _label.alignment = NSTextAlignmentCenter;
        _label.font = [NSFont systemFontOfSize:11.0 weight:NSFontWeightMedium];
        _label.textColor = [NSColor labelColor];
        _label.maximumNumberOfLines = 2;
        _label.lineBreakMode = NSLineBreakByWordWrapping;
        _label.editable = NO;
        _label.selectable = NO;
        _label.drawsBackground = NO;
        _label.bordered = NO;
        [self addSubview:_label];

        [self updateAppearance];
    }
    return self;
}

- (void)updateTrackingAreas {
    [super updateTrackingAreas];
    if (_tracking) [self removeTrackingArea:_tracking];
    _tracking = [[NSTrackingArea alloc] initWithRect:_circle.frame
                                             options:(NSTrackingMouseEnteredAndExited | NSTrackingActiveAlways)
                                               owner:self
                                            userInfo:nil];
    [self addTrackingArea:_tracking];
}

- (void)viewDidChangeEffectiveAppearance {
    [super viewDidChangeEffectiveAppearance];
    [self updateAppearance];
}

- (void)setActive:(BOOL)active {
    if (_active == active) return;
    _active = active;
    [self updateAppearance];
}

- (void)updateAppearance {
    BOOL dark = pbIsDarkAppearance(self.effectiveAppearance);
    NSColor *tint;

#if defined(__MAC_26_0)
    if (_usesNativeGlass) {
        if (@available(macOS 26.0, *)) {
            NSGlassEffectView *glass = (NSGlassEffectView *)_circleGlass;
            if (_active) {
                glass.tintColor = _pressed
                    ? [NSColor colorWithSRGBRed:0.06 green:0.38 blue:0.88 alpha:0.92]
                    : (_hovered ? [NSColor colorWithSRGBRed:0.16 green:0.54 blue:1.0 alpha:0.94]
                                : [NSColor colorWithSRGBRed:0.10 green:0.46 blue:0.98 alpha:0.88]);
                tint = [NSColor whiteColor];
            } else {
                if (_pressed) {
                    glass.tintColor = [NSColor colorWithWhite:(dark ? 1.0 : 0.0) alpha:0.18];
                } else if (_hovered) {
                    glass.tintColor = [NSColor colorWithWhite:(dark ? 1.0 : 0.0) alpha:0.10];
                } else {
                    glass.tintColor = nil;
                }
                tint = dark ? [NSColor colorWithWhite:0.97 alpha:0.94] : [NSColor colorWithWhite:0.10 alpha:0.92];
            }
            _iconView.contentTintColor = tint;
            if (_actionId == 9) {
                NSString *sym = _active ? @"eye.slash.fill" : @"eye.fill";
                _iconView.image = pbSymbolImage(sym, @"eye", 19.0, NSFontWeightMedium);
            }
            return;
        }
    }
#endif

    NSColor *bg;
    if (_active) {
        bg = _pressed
            ? [NSColor colorWithSRGBRed:0.10 green:0.38 blue:0.86 alpha:1.0]
            : (_hovered ? [NSColor colorWithSRGBRed:0.20 green:0.52 blue:1.0 alpha:1.0]
                        : [NSColor colorWithSRGBRed:0.14 green:0.46 blue:0.96 alpha:1.0]);
        tint = [NSColor whiteColor];
        _circle.layer.borderColor = [NSColor colorWithWhite:1.0 alpha:0.28].CGColor;
    } else {
        if (dark) {
            CGFloat a = _pressed ? 0.28 : (_hovered ? 0.21 : 0.13);
            bg = [NSColor colorWithWhite:1.0 alpha:a];
            tint = [NSColor colorWithWhite:0.96 alpha:0.92];
            _circle.layer.borderColor = [NSColor colorWithWhite:1.0 alpha:0.18].CGColor;
        } else {
            CGFloat a = _pressed ? 0.18 : (_hovered ? 0.13 : 0.08);
            bg = [NSColor colorWithWhite:0.0 alpha:a];
            tint = [NSColor colorWithWhite:0.12 alpha:0.90];
            _circle.layer.borderColor = [NSColor colorWithWhite:0.0 alpha:0.10].CGColor;
        }
    }
    _circle.layer.backgroundColor = bg.CGColor;
    _iconView.contentTintColor = tint;

    if (_actionId == 9) {
        NSString *sym = _active ? @"eye.slash.fill" : @"eye.fill";
        _iconView.image = pbSymbolImage(sym, @"eye", 19.0, NSFontWeightMedium);
    }
}

- (void)mouseEntered:(NSEvent *)event { _hovered = YES; [self updateAppearance]; }
- (void)mouseExited:(NSEvent *)event  { _hovered = NO; _pressed = NO; [self updateAppearance]; }
- (void)mouseDown:(NSEvent *)event    { _pressed = YES; [self updateAppearance]; }

- (void)mouseUp:(NSEvent *)event {
    NSPoint p = [self convertPoint:event.locationInWindow fromView:nil];
    BOOL inside = NSPointInRect(p, self.bounds);
    _pressed = NO;
    [self updateAppearance];
    if (inside && self.onTap) self.onTap(_actionId);
}

@end

// ============================================================================
// Fullscreen Pure-Black Clean Screen Window (press Esc 3x to exit)
// ============================================================================
@interface PBCleanScreenWindow : NSWindow
@property (nonatomic, copy) void (^onExitRequested)(void);
@end

@implementation PBCleanScreenWindow {
    int _escCount;
    NSTimeInterval _lastEscAt;
}

- (BOOL)canBecomeKeyWindow { return YES; }
- (BOOL)canBecomeMainWindow { return YES; }

- (void)keyDown:(NSEvent *)event {
    if (event.keyCode == kVK_Escape) {
        NSTimeInterval now = [NSDate timeIntervalSinceReferenceDate];
        if (now - _lastEscAt > 1.8) _escCount = 0;
        _lastEscAt = now;
        _escCount++;
        if (_escCount >= 3 && self.onExitRequested) self.onExitRequested();
        return;
    }
    if ((event.modifierFlags & NSEventModifierFlagCommand) &&
        ([[event.charactersIgnoringModifiers lowercaseString] isEqualToString:@"q"] ||
         [[event.charactersIgnoringModifiers lowercaseString] isEqualToString:@"w"])) {
        if (self.onExitRequested) self.onExitRequested();
        return;
    }
}

- (void)mouseDown:(NSEvent *)event {}
- (void)rightMouseDown:(NSEvent *)event {}
@end

// ============================================================================
// Clean Keyboard HUD Panel (mouse-clickable Unlock + optional CGEventTap)
// ============================================================================
@interface PBCleanKeyboardPanel : NSPanel
@property (nonatomic, copy) void (^onUnlock)(void);
@end

@implementation PBCleanKeyboardPanel
- (BOOL)canBecomeKeyWindow { return YES; }
- (void)keyDown:(NSEvent *)event {}
- (void)flagsChanged:(NSEvent *)event {}
@end

static CGEventRef pbKeyboardTapCallback(CGEventTapProxy proxy, CGEventType type, CGEventRef event, void *userInfo) {
    (void)proxy;
    if (type == kCGEventTapDisabledByTimeout || type == kCGEventTapDisabledByUserInput) {
        if (userInfo) {
            CFMachPortRef *portPtr = (CFMachPortRef *)userInfo;
            if (*portPtr) CGEventTapEnable(*portPtr, true);
        }
        return event;
    }
    if (type == kCGEventKeyDown || type == kCGEventKeyUp || type == kCGEventFlagsChanged) {
        return NULL;
    }
    return event;
}

// ============================================================================
// Main Controller: owns StatusBarView, 2-Tab Liquid Glass Popover & Overlays
// ============================================================================
@interface PBStatusBarController : NSObject <NSPopoverDelegate>
@property (nonatomic, strong) NSStatusItem *statusItem;
@property (nonatomic, strong) NSMenu *contextMenu;
@property (nonatomic, assign) PBActionCallback onAction;
@property (nonatomic, assign) PBPopoverOpenCallback onPopoverOpen;
@property (nonatomic, assign) PBSimpleCallback onOpenSettings;
@property (nonatomic, assign) PBSimpleCallback onEnergyScan;
@property (nonatomic, assign) BOOL popoverOpen;
@property (nonatomic, assign) int activeTab; // 0 = Controls, 1 = Power
@end

@implementation PBStatusBarController {
    PBStatusBarView *_barView;
    NSPopover *_popover;
    NSView *_outerContainer;
    NSView *_innerRoot;
    NSView *_headerView;
    NSView *_controlsTabView;
    NSView *_powerTabView;

    // Header elements (always pinned to top)
    NSView *_statusDot;
    NSTextField *_phoneStatusLabel;
    PBGlassCard *_uptimePill;
    NSTextField *_uptimeLabel;
    NSTextField *_detailStatsLabel;
    NSSegmentedControl *_tabControl;

    // Controls tab elements
    NSMutableArray<PBQuickTile *> *_tiles;
    PBClickableFooterBar *_powerFooter;

    // Power tab elements
    NSTextField *_pwrTitleLabel;
    NSTextField *_pwrWattsLabel;
    NSButton *_pwrBadgeBtn;
    NSView *_batTrack;
    NSView *_batFill;
    NSTextField *_batSubLabel;
    PBPowerSparklineView *_sparkline;
    PBPowerFlowView *_flowView;
    PBGlassCard *_healthCard;
    NSTextField *_healthValLabel;
    NSTextField *_healthSubLabel;
    PBGlassCard *_cyclesCard;
    NSTextField *_cyclesValLabel;
    NSTextField *_cyclesSubLabel;
    PBGlassCard *_tempCard;
    NSTextField *_tempValLabel;
    NSTextField *_tempSubLabel;
    PBGlassCard *_adapterCard;
    NSTextField *_adapterValLabel;
    NSTextField *_adapterSubLabel;
    NSButton *_scanEnergyBtn;
    PBProcessEnergyListView *_energyListView;

    // Remaining-time duration vs ETA toggle
    BOOL _showEtaInsteadOfDuration;
    NSString *_lastRemainDuration;
    NSString *_lastRemainEta;
    BOOL _lastBadgeIsAdapter;

    id _outsideClickMonitor;

    // Cached bar strings for zero-redraw diffing
    BOOL _lastShowStats;
    BOOL _lastPhoneConnected;
    BOOL _lastIsCharging;
    NSString *_lastNetUp;
    NSString *_lastNetDown;
    NSString *_lastSsdPct;
    NSString *_lastMemPct;
    NSString *_lastCpuPct;
    NSString *_lastPowerVal;
    NSString *_lastPowerLabel;
    NSString *_lastUptimeText;
    NSString *_lastPhoneStatus;
    NSString *_lastDetailLine;
    NSString *_lastPowerFooter;

    // Native IOKit Keep Screen On assertion
    IOPMAssertionID _keepScreenOnAssertion;
    BOOL _keepScreenOnActive;

    // Native Hide Notch backdrop windows
    BOOL _hideNotchActive;
    NSMutableArray<NSWindow *> *_notchWindows;

    // Native Clean Screen overlay windows
    BOOL _cleanScreenActive;
    NSMutableArray<PBCleanScreenWindow *> *_cleanScreenWindows;

    // Native Clean Keyboard mode
    BOOL _cleanKeyboardActive;
    PBCleanKeyboardPanel *_cleanKeyboardPanel;
    CFMachPortRef _keyboardTap;
    CFRunLoopSourceRef _keyboardTapSource;
}

static const CGFloat kPopoverWidth = 468.0;
static const CGFloat kHeaderHeight = 100.0;
static const CGFloat kControlsTabHeight = 338.0; // total 438
static const CGFloat kPowerTabHeight = 456.0;    // total 556

- (instancetype)initWithStatusItem:(NSStatusItem *)item
                       contextMenu:(NSMenu *)menu
                          onAction:(PBActionCallback)onAction
                     onPopoverOpen:(PBPopoverOpenCallback)onPopoverOpen
                    onOpenSettings:(PBSimpleCallback)onOpenSettings
                      onEnergyScan:(PBSimpleCallback)onEnergyScan {
    self = [super init];
    if (self) {
        _statusItem = item;
        _contextMenu = menu;
        _onAction = onAction;
        _onPopoverOpen = onPopoverOpen;
        _onOpenSettings = onOpenSettings;
        _onEnergyScan = onEnergyScan;
        _tiles = [NSMutableArray arrayWithCapacity:PBActionCount];
        _notchWindows = [NSMutableArray array];
        _cleanScreenWindows = [NSMutableArray array];

        NSStatusBarButton *btn = item.button;
        btn.image = nil;
        btn.title = @"";
        [item setMenu:nil];
        [btn setTarget:self];
        [btn setAction:@selector(statusBarClicked:)];
        [btn sendActionOn:(NSEventMaskLeftMouseUp | NSEventMaskRightMouseUp)];

        CGFloat thickness = [NSStatusBar systemStatusBar].thickness;
        if (thickness <= 0) thickness = 22.0;
        _barView = [[PBStatusBarView alloc] initWithFrame:NSMakeRect(0, 0, 28.0, thickness)];
        [btn addSubview:_barView];
        item.length = 28.0;

        [self buildPopover];

        [[NSNotificationCenter defaultCenter] addObserver:self
                                                 selector:@selector(screensDidChange:)
                                                     name:NSApplicationDidChangeScreenParametersNotification
                                                   object:nil];
    }
    return self;
}

- (void)buildPopover {
    CGFloat width = kPopoverWidth;
    CGFloat height = kHeaderHeight + kControlsTabHeight;

    NSViewController *vc = [[NSViewController alloc] init];
    NSView *root = nil;

#if defined(__MAC_26_0)
    if (@available(macOS 26.0, *)) {
        NSGlassEffectView *outerGlass = [[NSGlassEffectView alloc] initWithFrame:NSMakeRect(0, 0, width, height)];
        outerGlass.style = NSGlassEffectViewStyleRegular;
        outerGlass.cornerRadius = 20.0;
        outerGlass.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;

        NSGlassEffectContainerView *container = [[NSGlassEffectContainerView alloc] initWithFrame:NSMakeRect(0, 0, width, height)];
        container.spacing = 12.0;
        container.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;

        NSView *inner = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, width, height)];
        inner.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
        container.contentView = inner;
        outerGlass.contentView = container;

        vc.view = outerGlass;
        _outerContainer = outerGlass;
        root = inner;
    }
#endif
    if (!root) {
        NSVisualEffectView *vev = [[NSVisualEffectView alloc] initWithFrame:NSMakeRect(0, 0, width, height)];
        vev.material = NSVisualEffectMaterialPopover;
        vev.blendingMode = NSVisualEffectBlendingModeBehindWindow;
        vev.state = NSVisualEffectStateActive;
        vev.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
        vc.view = vev;
        _outerContainer = vev;
        root = vev;
    }
    _innerRoot = root;

    // ------------------------------------------------------------------------
    // Always-visible Header (pinned to top when popover height changes)
    // ------------------------------------------------------------------------
    _headerView = [[NSView alloc] initWithFrame:NSMakeRect(0, height - kHeaderHeight, width, kHeaderHeight)];
    _headerView.autoresizingMask = NSViewWidthSizable | NSViewMinYMargin;
    [root addSubview:_headerView];

    CGFloat hy = kHeaderHeight - 32.0;
    _statusDot = [[NSView alloc] initWithFrame:NSMakeRect(18.0, hy + 6.0, 8.0, 8.0)];
    _statusDot.wantsLayer = YES;
    _statusDot.layer.cornerRadius = 4.0;
    _statusDot.layer.backgroundColor = [NSColor secondaryLabelColor].CGColor;
    [_headerView addSubview:_statusDot];

    NSTextField *brand = [NSTextField labelWithString:@"PhoneBox"];
    brand.frame = NSMakeRect(32.0, hy + 1.0, 74.0, 18.0);
    brand.font = [NSFont systemFontOfSize:13.0 weight:NSFontWeightSemibold];
    brand.textColor = [NSColor labelColor];
    [_headerView addSubview:brand];

    _phoneStatusLabel = [NSTextField labelWithString:@"Waiting for phone…"];
    _phoneStatusLabel.frame = NSMakeRect(106.0, hy + 2.0, 150.0, 16.0);
    _phoneStatusLabel.font = [NSFont systemFontOfSize:11.0 weight:NSFontWeightRegular];
    _phoneStatusLabel.textColor = [NSColor secondaryLabelColor];
    _phoneStatusLabel.lineBreakMode = NSLineBreakByTruncatingTail;
    [_headerView addSubview:_phoneStatusLabel];

    // Mac Uptime Pill (right-aligned next to settings & menu buttons)
    _uptimePill = [[PBGlassCard alloc] initWithFrame:NSMakeRect(width - 206.0, hy - 1.0, 124.0, 22.0) radius:11.0];
    _uptimePill.toolTip = @"Mac system uptime (including sleep)";
    NSImageView *clockIcon = [[NSImageView alloc] initWithFrame:NSMakeRect(7.0, 4.0, 13.0, 13.0)];
    clockIcon.image = pbSymbolImage(@"clock", @"timer", 10.5, NSFontWeightMedium);
    clockIcon.contentTintColor = [NSColor secondaryLabelColor];
    [_uptimePill addSubview:clockIcon];

    _uptimeLabel = [NSTextField labelWithString:@"Up —"];
    _uptimeLabel.frame = NSMakeRect(22.0, 3.0, 96.0, 15.0);
    _uptimeLabel.font = [NSFont monospacedDigitSystemFontOfSize:10.5 weight:NSFontWeightMedium];
    _uptimeLabel.textColor = [NSColor labelColor];
    _uptimeLabel.lineBreakMode = NSLineBreakByTruncatingTail;
    [_uptimePill addSubview:_uptimeLabel];
    [_headerView addSubview:_uptimePill];

    NSButton *settingsBtn = [self makeHeaderButtonWithFrame:NSMakeRect(width - 74.0, hy - 2.0, 26.0, 24.0)
                                                     symbol:@"gearshape"
                                                    tooltip:@"Open PhoneBox Settings"
                                                     action:@selector(openSettingsClicked:)];
    [_headerView addSubview:settingsBtn];

    NSButton *menuBtn = [self makeHeaderButtonWithFrame:NSMakeRect(width - 44.0, hy - 2.0, 26.0, 24.0)
                                                 symbol:@"ellipsis.circle"
                                                tooltip:@"PhoneBox Menu"
                                                 action:@selector(moreMenuClicked:)];
    [_headerView addSubview:menuBtn];

    // Live metrics subtitle strip
    _detailStatsLabel = [NSTextField labelWithString:@"CPU —  ·  MEM —  ·  SSD —"];
    _detailStatsLabel.frame = NSMakeRect(18.0, kHeaderHeight - 54.0, width - 36.0, 15.0);
    _detailStatsLabel.font = [NSFont monospacedDigitSystemFontOfSize:10.5 weight:NSFontWeightRegular];
    _detailStatsLabel.textColor = [NSColor secondaryLabelColor];
    _detailStatsLabel.lineBreakMode = NSLineBreakByTruncatingTail;
    [_headerView addSubview:_detailStatsLabel];

    // Native Liquid Glass Segmented Tab Control: Controls | Power
    _tabControl = [NSSegmentedControl segmentedControlWithLabels:@[@"Controls", @"Power"]
                                                    trackingMode:NSSegmentSwitchTrackingSelectOne
                                                          target:self
                                                          action:@selector(tabChanged:)];
    _tabControl.frame = NSMakeRect(floor((width - 240.0) * 0.5), 11.0, 240.0, 25.0);
    _tabControl.segmentStyle = NSSegmentStyleRounded;
    [_tabControl setWidth:116.0 forSegment:0];
    [_tabControl setWidth:116.0 forSegment:1];
    _tabControl.selectedSegment = 0;
    [_headerView addSubview:_tabControl];

    NSBox *sep = [[NSBox alloc] initWithFrame:NSMakeRect(16.0, 1.0, width - 32.0, 1.0)];
    sep.boxType = NSBoxSeparator;
    [_headerView addSubview:sep];

    // ------------------------------------------------------------------------
    // Tab 0: Controls (15 circular Liquid Glass tiles + clickable Power Footer)
    // ------------------------------------------------------------------------
    _controlsTabView = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, width, kControlsTabHeight)];
    _controlsTabView.autoresizingMask = NSViewWidthSizable | NSViewMaxYMargin;
    [root addSubview:_controlsTabView];

    CGFloat gridLeft = 24.0;
    CGFloat tileW = 84.0;
    CGFloat tileH = 84.0;
    CGFloat rowStep = 94.0;
    CGFloat firstRowY = kControlsTabHeight - 12.0 - tileH;

    __weak typeof(self) weakSelf = self;
    for (int i = 0; i < PBActionCount; i++) {
        int row = i / 5;
        int col = i % 5;
        NSRect tileFrame = NSMakeRect(gridLeft + col * tileW, firstRowY - row * rowStep, tileW, tileH);
        PBQuickTile *tile = [[PBQuickTile alloc] initWithFrame:tileFrame actionId:i spec:kActionSpecs[i]];
        tile.onTap = ^(int aid) {
            PBStatusBarController *strongSelf = weakSelf;
            if (!strongSelf) return;
            if (aid == 0 || aid == 4 || aid == 6 || aid == 7 || aid == 8 || aid == 13) {
                [strongSelf closePopover];
            }
            if (strongSelf.onAction) strongSelf.onAction(aid);
        };
        [_controlsTabView addSubview:tile];
        [_tiles addObject:tile];
    }

    _powerFooter = [[PBClickableFooterBar alloc] initWithFrame:NSMakeRect(18.0, 12.0, width - 36.0, 32.0)];
    _powerFooter.onClick = ^{ [weakSelf switchToTab:1]; };
    [_controlsTabView addSubview:_powerFooter];

    // ------------------------------------------------------------------------
    // Tab 1: Power (PowerFlow / Trickle native Liquid Glass dashboard)
    // ------------------------------------------------------------------------
    _powerTabView = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, width, kPowerTabHeight)];
    _powerTabView.autoresizingMask = NSViewWidthSizable | NSViewMaxYMargin;
    _powerTabView.hidden = YES;
    [root addSubview:_powerTabView];
    [self buildPowerTabWithWidth:width height:kPowerTabHeight];

    _popover = [[NSPopover alloc] init];
    _popover.contentViewController = vc;
    _popover.contentSize = NSMakeSize(width, height);
    _popover.behavior = NSPopoverBehaviorTransient;
    _popover.animates = YES;
    _popover.delegate = self;
}

- (void)buildPowerTabWithWidth:(CGFloat)width height:(CGFloat)h {
    CGFloat pad = 16.0;
    CGFloat cardW = width - pad * 2.0;

    // 1. Hero Power + Battery Bar + Live Sparkline Card (top)
    CGFloat heroH = 114.0;
    CGFloat heroY = h - 12.0 - heroH;
    PBGlassCard *hero = [[PBGlassCard alloc] initWithFrame:NSMakeRect(pad, heroY, cardW, heroH) radius:14.0];
    [_powerTabView addSubview:hero];

    _pwrTitleLabel = [NSTextField labelWithString:@"System Power"];
    _pwrTitleLabel.frame = NSMakeRect(14.0, heroH - 26.0, 180.0, 16.0);
    _pwrTitleLabel.font = [NSFont systemFontOfSize:11.5 weight:NSFontWeightSemibold];
    _pwrTitleLabel.textColor = [NSColor secondaryLabelColor];
    [hero addSubview:_pwrTitleLabel];

    _pwrWattsLabel = [NSTextField labelWithString:@"— W"];
    _pwrWattsLabel.frame = NSMakeRect(14.0, heroH - 64.0, 170.0, 36.0);
    _pwrWattsLabel.font = [NSFont monospacedDigitSystemFontOfSize:29.0 weight:NSFontWeightBold];
    _pwrWattsLabel.textColor = [NSColor labelColor];
    [hero addSubview:_pwrWattsLabel];

    // Interactive Badge (Adapter rating when plugged, or clickable Duration <-> ETA on battery)
    _pwrBadgeBtn = [[NSButton alloc] initWithFrame:NSMakeRect(cardW - 156.0, heroH - 32.0, 142.0, 22.0)];
    _pwrBadgeBtn.bordered = NO;
    _pwrBadgeBtn.wantsLayer = YES;
    _pwrBadgeBtn.layer.cornerRadius = 7.0;
    _pwrBadgeBtn.layer.backgroundColor = [NSColor colorWithSRGBRed:0.14 green:0.46 blue:0.96 alpha:0.90].CGColor;
    _pwrBadgeBtn.font = [NSFont monospacedDigitSystemFontOfSize:10.5 weight:NSFontWeightSemibold];
    _pwrBadgeBtn.contentTintColor = [NSColor whiteColor];
    _pwrBadgeBtn.title = @"--";
    _pwrBadgeBtn.target = self;
    _pwrBadgeBtn.action = @selector(powerBadgeClicked:);
    [hero addSubview:_pwrBadgeBtn];

    // Battery progress bar + mAh caption on bottom-left of hero
    _batTrack = [[NSView alloc] initWithFrame:NSMakeRect(14.0, 28.0, 160.0, 6.0)];
    _batTrack.wantsLayer = YES;
    _batTrack.layer.cornerRadius = 3.0;
    _batTrack.layer.backgroundColor = [NSColor colorWithWhite:0.5 alpha:0.25].CGColor;
    [hero addSubview:_batTrack];

    _batFill = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, 80.0, 6.0)];
    _batFill.wantsLayer = YES;
    _batFill.layer.cornerRadius = 3.0;
    _batFill.layer.backgroundColor = [NSColor systemGreenColor].CGColor;
    [_batTrack addSubview:_batFill];

    _batSubLabel = [NSTextField labelWithString:@"—%  ·  — / — mAh"];
    _batSubLabel.frame = NSMakeRect(14.0, 10.0, 190.0, 14.0);
    _batSubLabel.font = [NSFont monospacedDigitSystemFontOfSize:10.0 weight:NSFontWeightRegular];
    _batSubLabel.textColor = [NSColor secondaryLabelColor];
    [hero addSubview:_batSubLabel];

    // Live Wattage Sparkline on right half of hero
    _sparkline = [[PBPowerSparklineView alloc] initWithFrame:NSMakeRect(190.0, 10.0, cardW - 202.0, 66.0)];
    [hero addSubview:_sparkline];

    // 2. Live Power Flow Diagram Card
    CGFloat flowH = 74.0;
    CGFloat flowY = heroY - 10.0 - flowH;
    _flowView = [[PBPowerFlowView alloc] initWithFrame:NSMakeRect(pad, flowY, cardW, flowH) radius:14.0];
    [_powerTabView addSubview:_flowView];

    // 3. 4 Compact Detail Mini-Cards: Health | Cycles | Temp | Adapter
    CGFloat miniH = 66.0;
    CGFloat miniY = flowY - 10.0 - miniH;
    CGFloat miniGap = 8.0;
    CGFloat miniW = floor((cardW - miniGap * 3.0) / 4.0);

    _healthCard  = [self makeMiniCardIn:_powerTabView frame:NSMakeRect(pad + (miniW + miniGap) * 0, miniY, miniW, miniH) title:@"HEALTH"  valOut:&_healthValLabel  subOut:&_healthSubLabel];
    _cyclesCard  = [self makeMiniCardIn:_powerTabView frame:NSMakeRect(pad + (miniW + miniGap) * 1, miniY, miniW, miniH) title:@"CYCLES"  valOut:&_cyclesValLabel  subOut:&_cyclesSubLabel];
    _tempCard    = [self makeMiniCardIn:_powerTabView frame:NSMakeRect(pad + (miniW + miniGap) * 2, miniY, miniW, miniH) title:@"TEMP"    valOut:&_tempValLabel    subOut:&_tempSubLabel];
    _adapterCard = [self makeMiniCardIn:_powerTabView frame:NSMakeRect(pad + (miniW + miniGap) * 3, miniY, cardW - (miniW + miniGap) * 3, miniH) title:@"ADAPTER" valOut:&_adapterValLabel subOut:&_adapterSubLabel];

    // 4. Top Energy Apps Card (on-demand via `top -l 2 -o power`)
    CGFloat appH = miniY - 10.0 - 12.0;
    PBGlassCard *appCard = [[PBGlassCard alloc] initWithFrame:NSMakeRect(pad, 12.0, cardW, appH) radius:14.0];
    [_powerTabView addSubview:appCard];

    NSTextField *appTitle = [NSTextField labelWithString:@"Top Energy Apps"];
    appTitle.frame = NSMakeRect(12.0, appH - 25.0, 140.0, 16.0);
    appTitle.font = [NSFont systemFontOfSize:11.5 weight:NSFontWeightSemibold];
    appTitle.textColor = [NSColor labelColor];
    [appCard addSubview:appTitle];

    NSTextField *appHint = [NSTextField labelWithString:@"Activity Monitor impact · on-demand"];
    appHint.frame = NSMakeRect(128.0, appH - 24.0, 210.0, 14.0);
    appHint.font = [NSFont systemFontOfSize:9.5 weight:NSFontWeightRegular];
    appHint.textColor = [NSColor tertiaryLabelColor];
    [appCard addSubview:appHint];

    _scanEnergyBtn = [NSButton buttonWithTitle:@"Scan" target:self action:@selector(scanEnergyClicked:)];
    _scanEnergyBtn.frame = NSMakeRect(cardW - 76.0, appH - 28.0, 66.0, 22.0);
    _scanEnergyBtn.bezelStyle = NSBezelStyleInline;
    _scanEnergyBtn.font = [NSFont systemFontOfSize:10.5 weight:NSFontWeightSemibold];
    [appCard addSubview:_scanEnergyBtn];

    _energyListView = [[PBProcessEnergyListView alloc] initWithFrame:NSMakeRect(8.0, 6.0, cardW - 16.0, appH - 36.0)];
    [appCard addSubview:_energyListView];
}

- (PBGlassCard *)makeMiniCardIn:(NSView *)parent frame:(NSRect)frame title:(NSString *)title
                         valOut:(NSTextField * __strong *)valOut subOut:(NSTextField * __strong *)subOut {
    PBGlassCard *card = [[PBGlassCard alloc] initWithFrame:frame radius:12.0];
    [parent addSubview:card];

    NSTextField *t = [NSTextField labelWithString:title];
    t.frame = NSMakeRect(8.0, frame.size.height - 19.0, frame.size.width - 16.0, 12.0);
    t.font = [NSFont systemFontOfSize:9.0 weight:NSFontWeightSemibold];
    t.textColor = [NSColor tertiaryLabelColor];
    [card addSubview:t];

    NSTextField *v = [NSTextField labelWithString:@"—"];
    v.frame = NSMakeRect(8.0, frame.size.height - 42.0, frame.size.width - 16.0, 21.0);
    v.font = [NSFont monospacedDigitSystemFontOfSize:15.5 weight:NSFontWeightBold];
    v.textColor = [NSColor labelColor];
    v.lineBreakMode = NSLineBreakByTruncatingTail;
    [card addSubview:v];

    NSTextField *s = [NSTextField labelWithString:@""];
    s.frame = NSMakeRect(8.0, 7.0, frame.size.width - 16.0, 13.0);
    s.font = [NSFont monospacedDigitSystemFontOfSize:9.5 weight:NSFontWeightRegular];
    s.textColor = [NSColor secondaryLabelColor];
    s.lineBreakMode = NSLineBreakByTruncatingTail;
    [card addSubview:s];

    if (valOut) *valOut = v;
    if (subOut) *subOut = s;
    return card;
}

- (void)tabChanged:(NSSegmentedControl *)sender {
    [self switchToTab:(int)sender.selectedSegment];
}

- (void)switchToTab:(int)tab {
    _activeTab = (tab == 1) ? 1 : 0;
    _tabControl.selectedSegment = _activeTab;
    BOOL showPower = (_activeTab == 1);
    _controlsTabView.hidden = showPower;
    _powerTabView.hidden = !showPower;

    CGFloat targetH = kHeaderHeight + (showPower ? kPowerTabHeight : kControlsTabHeight);
    _popover.contentSize = NSMakeSize(kPopoverWidth, targetH);

    if (_onPopoverOpen) _onPopoverOpen();
    if (showPower && _energyListView.rows.count == 0 && !_energyListView.scanning && _onEnergyScan) {
        _onEnergyScan();
    }
}

- (void)powerBadgeClicked:(id)sender {
    if (_lastBadgeIsAdapter) return;
    _showEtaInsteadOfDuration = !_showEtaInsteadOfDuration;
    [self refreshBatteryBadgeTitle];
}

- (void)refreshBatteryBadgeTitle {
    if (_lastBadgeIsAdapter) return;
    NSString *val = _showEtaInsteadOfDuration ? (_lastRemainEta ?: @"--") : (_lastRemainDuration ?: @"--");
    _pwrBadgeBtn.title = [val isEqualToString:@"--"] ? @"Estimating…" : [NSString stringWithFormat:@"%@ ⇅", val];
}

- (void)scanEnergyClicked:(id)sender {
    if (_onEnergyScan) _onEnergyScan();
}

- (NSButton *)makeHeaderButtonWithFrame:(NSRect)frame symbol:(NSString *)sym tooltip:(NSString *)tip action:(SEL)sel {
    NSButton *b = [[NSButton alloc] initWithFrame:frame];
    b.bezelStyle = NSBezelStyleTexturedRounded;
    b.bordered = NO;
    b.imagePosition = NSImageOnly;
    b.image = pbSymbolImage(sym, nil, 14.0, NSFontWeightRegular);
    b.contentTintColor = [NSColor secondaryLabelColor];
    b.toolTip = tip;
    b.target = self;
    b.action = sel;
    return b;
}

- (void)statusBarClicked:(id)sender {
    NSEvent *ev = [NSApp currentEvent];
    BOOL isRight = (ev.type == NSEventTypeRightMouseUp) || ((ev.modifierFlags & NSEventModifierFlagControl) != 0);
    if (isRight) {
        [self showContextMenu];
        return;
    }
    if (_popover.isShown) [self closePopover];
    else [self openPopover];
}

- (void)openPopover {
    if (!_statusItem.button) return;
    _popoverOpen = YES;
    if (_onPopoverOpen) _onPopoverOpen();
    [_popover showRelativeToRect:_statusItem.button.bounds ofView:_statusItem.button preferredEdge:NSRectEdgeMinY];
    [NSApp activateIgnoringOtherApps:YES];

    if (!_outsideClickMonitor) {
        __weak typeof(self) weakSelf = self;
        _outsideClickMonitor = [NSEvent addGlobalMonitorForEventsMatchingMask:(NSEventMaskLeftMouseDown | NSEventMaskRightMouseDown)
                                                                      handler:^(NSEvent *e) {
            [weakSelf closePopover];
        }];
    }
}

- (void)closePopover {
    if (_popover.isShown) [_popover performClose:nil];
    _popoverOpen = NO;
    [self removeOutsideMonitor];
}

- (void)popoverDidClose:(NSNotification *)notification {
    _popoverOpen = NO;
    [self removeOutsideMonitor];
}

- (void)removeOutsideMonitor {
    if (_outsideClickMonitor) {
        [NSEvent removeMonitor:_outsideClickMonitor];
        _outsideClickMonitor = nil;
    }
}

- (void)openSettingsClicked:(id)sender {
    [self closePopover];
    if (_onOpenSettings) _onOpenSettings();
}

- (void)moreMenuClicked:(id)sender {
    [self closePopover];
    [self showContextMenu];
}

- (void)showContextMenu {
    [self closePopover];
    if (!_contextMenu || !_statusItem.button) return;
    [_contextMenu popUpMenuPositioningItem:nil atLocation:NSMakePoint(0, -4) inView:_statusItem.button];
}

- (void)updateStatsShow:(BOOL)showStats
         phoneConnected:(BOOL)phoneConnected
                  netUp:(const char *)netUp
                netDown:(const char *)netDown
                 ssdPct:(const char *)ssdPct
                 memPct:(const char *)memPct
                 cpuPct:(const char *)cpuPct
               powerVal:(const char *)powerVal
             powerLabel:(const char *)powerLabel
             isCharging:(BOOL)isCharging
             uptimeText:(const char *)uptimeText
            phoneStatus:(const char *)phoneStatus
             detailLine:(const char *)detailLine
            powerFooter:(const char *)powerFooter {
    NSString *up = pbOptStr(netUp);
    NSString *dn = pbOptStr(netDown);
    NSString *ssd = pbOptStr(ssdPct);
    NSString *mem = pbOptStr(memPct);
    NSString *cpu = pbOptStr(cpuPct);
    NSString *pv = pbOptStr(powerVal);
    NSString *pl = pbOptStr(powerLabel);
    NSString *ut = pbOptStr(uptimeText);
    NSString *ps = pbOptStr(phoneStatus);
    NSString *dl = pbOptStr(detailLine);
    NSString *pf = pbOptStr(powerFooter);

    BOOL barChanged = (showStats != _lastShowStats)
        || (phoneConnected != _lastPhoneConnected)
        || (isCharging != _lastIsCharging)
        || ![up isEqualToString:(_lastNetUp ?: @"")]
        || ![dn isEqualToString:(_lastNetDown ?: @"")]
        || ![ssd isEqualToString:(_lastSsdPct ?: @"")]
        || ![mem isEqualToString:(_lastMemPct ?: @"")]
        || ![cpu isEqualToString:(_lastCpuPct ?: @"")]
        || ![pv isEqualToString:(_lastPowerVal ?: @"")]
        || ![pl isEqualToString:(_lastPowerLabel ?: @"")];

    if (barChanged) {
        _lastShowStats = showStats;
        _lastPhoneConnected = phoneConnected;
        _lastIsCharging = isCharging;
        _lastNetUp = up;
        _lastNetDown = dn;
        _lastSsdPct = ssd;
        _lastMemPct = mem;
        _lastCpuPct = cpu;
        _lastPowerVal = pv;
        _lastPowerLabel = pl;

        _barView.showStats = showStats;
        _barView.phoneConnected = phoneConnected;
        _barView.netUp = up;
        _barView.netDown = dn;
        _barView.ssdPct = ssd;
        _barView.memPct = mem;
        _barView.cpuPct = cpu;
        _barView.powerVal = pv;
        _barView.powerLabel = pl;
        _barView.isCharging = isCharging;

        CGFloat w = [_barView preferredWidth];
        CGFloat h = [NSStatusBar systemStatusBar].thickness;
        if (h <= 0) h = 22.0;
        if (fabs(_statusItem.length - w) > 0.5) {
            _statusItem.length = w;
            _barView.frame = NSMakeRect(0, 0, w, h);
        }
        [_barView setNeedsDisplay:YES];
    }

    if (_popoverOpen) {
        if (![ps isEqualToString:(_lastPhoneStatus ?: @"")]) {
            _lastPhoneStatus = ps;
            _phoneStatusLabel.stringValue = ps;
        }
        _statusDot.layer.backgroundColor = phoneConnected
            ? [NSColor colorWithSRGBRed:0.19 green:0.82 blue:0.35 alpha:1.0].CGColor
            : [NSColor secondaryLabelColor].CGColor;
        if (ut.length > 0 && ![ut isEqualToString:(_lastUptimeText ?: @"")]) {
            _lastUptimeText = ut;
            _uptimeLabel.stringValue = ut;
        }
        if (dl.length > 0 && ![dl isEqualToString:(_lastDetailLine ?: @"")]) {
            _lastDetailLine = dl;
            _detailStatsLabel.stringValue = dl;
        }
        if (pf.length > 0 && ![pf isEqualToString:(_lastPowerFooter ?: @"")]) {
            _lastPowerFooter = pf;
            _powerFooter.textLabel.stringValue = pf;
            _powerFooter.boltIcon.contentTintColor = isCharging
                ? [NSColor colorWithSRGBRed:0.20 green:0.84 blue:0.46 alpha:1.0]
                : [NSColor systemCyanColor];
        }
    }
}

- (void)updatePowerJson:(const char *)jsonUtf8 {
    if (!jsonUtf8 || jsonUtf8[0] == '\0') return;
    NSData *data = [NSData dataWithBytes:jsonUtf8 length:strlen(jsonUtf8)];
    NSError *err = nil;
    id obj = [NSJSONSerialization JSONObjectWithData:data options:0 error:&err];
    if (err || ![obj isKindOfClass:[NSDictionary class]]) return;
    NSDictionary *d = (NSDictionary *)obj;

    BOOL isCharging = [d[@"isCharging"] boolValue];
    BOOL fullyCharged = [d[@"fullyCharged"] boolValue];
    BOOL externalConnected = [d[@"externalConnected"] boolValue];
    double sysLoad = [d[@"systemLoadW"] doubleValue];
    double sysIn = [d[@"systemInW"] doubleValue];
    double adapterDraw = [d[@"adapterDrawW"] doubleValue];
    double batPower = [d[@"batteryPowerW"] doubleValue];
    double lossW = [d[@"efficiencyLossW"] doubleValue];
    double screenW = [d[@"screenPowerW"] doubleValue];
    BOOL screenAvail = [d[@"screenPowerAvailable"] boolValue];
    double socW = [d[@"socPowerW"] doubleValue];
    BOOL socAvail = [d[@"socPowerAvailable"] boolValue];
    int batPct = [d[@"batteryPercent"] intValue];
    int curMah = [d[@"currentMah"] intValue];
    int fullMah = [d[@"fullChargeMah"] intValue];
    int designMah = [d[@"designMah"] intValue];
    id healthObj = d[@"healthPercent"];
    BOOL hasHealth = (healthObj && healthObj != [NSNull null]);
    double healthPct = hasHealth ? [healthObj doubleValue] : 0.0;
    int cycles = [d[@"cycleCount"] intValue];
    int designCycles = [d[@"designCycleCount"] intValue];
    id tempObj = d[@"batteryTempC"];
    BOOL hasTemp = (tempObj && tempObj != [NSNull null]);
    double tempC = hasTemp ? [tempObj doubleValue] : 0.0;
    double voltV = [d[@"voltageV"] doubleValue];
    double ampA = [d[@"amperageA"] doubleValue];

    int ratedW = [d[@"adapterRatedW"] intValue];
    double adV = [d[@"adapterVoltageV"] doubleValue];
    double adA = [d[@"adapterAmperageA"] doubleValue];
    int pdTier = [d[@"adapterPowerTier"] intValue];
    BOOL adWireless = [d[@"adapterIsWireless"] boolValue];
    NSString *adDesc = [d[@"adapterDescription"] isKindOfClass:[NSString class]] ? d[@"adapterDescription"] : nil;
    NSString *adName = [d[@"adapterName"] isKindOfClass:[NSString class]] ? d[@"adapterName"] : nil;
    NSString *remainDur = [d[@"remainDuration"] isKindOfClass:[NSString class]] ? d[@"remainDuration"] : @"--";
    NSString *remainEta = [d[@"remainEta"] isKindOfClass:[NSString class]] ? d[@"remainEta"] : @"--";
    NSString *healthTrend = [d[@"healthTrend"] isKindOfClass:[NSString class]] ? d[@"healthTrend"] : @"";
    NSString *healthTooltip = [d[@"healthTooltip"] isKindOfClass:[NSString class]] ? d[@"healthTooltip"] : @"";

    // Hero title + main Wattage
    double heroW = (isCharging && sysIn > 0.0) ? sysIn : sysLoad;
    if (isCharging) {
        _pwrTitleLabel.stringValue = @"Charging Power";
        _pwrWattsLabel.textColor = [NSColor colorWithSRGBRed:0.20 green:0.86 blue:0.48 alpha:1.0];
    } else if (externalConnected) {
        _pwrTitleLabel.stringValue = fullyCharged ? @"Plugged In · Full" : @"System Power · AC";
        _pwrWattsLabel.textColor = [NSColor labelColor];
    } else {
        _pwrTitleLabel.stringValue = @"System Power · Battery";
        _pwrWattsLabel.textColor = [NSColor labelColor];
    }
    _pwrWattsLabel.stringValue = [NSString stringWithFormat:@"%.1f W", heroW];

    // Top-right badge: Adapter specs when plugged in, clickable Duration <-> ETA on battery
    _lastRemainDuration = remainDur;
    _lastRemainEta = remainEta;
    if (externalConnected && ratedW > 0) {
        _lastBadgeIsAdapter = YES;
        _pwrBadgeBtn.layer.backgroundColor = (isCharging
            ? [NSColor colorWithSRGBRed:0.14 green:0.68 blue:0.36 alpha:0.92]
            : [NSColor colorWithSRGBRed:0.14 green:0.46 blue:0.96 alpha:0.92]).CGColor;
        _pwrBadgeBtn.title = [NSString stringWithFormat:@"%dW (%.0fV, %.2fA)", ratedW, adV, adA];
        NSMutableArray<NSString *> *tipLines = [NSMutableArray array];
        if (adName.length > 0) [tipLines addObject:adName];
        [tipLines addObject:[NSString stringWithFormat:@"Live draw: %.1f W / %d W rated", adapterDraw, ratedW]];
        if (adV > 0 || adA > 0) [tipLines addObject:[NSString stringWithFormat:@"Negotiated: %.1f V · %.2f A", adV, adA]];
        if (pdTier > 0) [tipLines addObject:[NSString stringWithFormat:@"USB-C PD Tier: %d", pdTier]];
        if (adWireless) [tipLines addObject:@"Type: Wireless"];
        else if (adDesc.length > 0) [tipLines addObject:[NSString stringWithFormat:@"Type: %@", adDesc]];
        if (lossW > 0) [tipLines addObject:[NSString stringWithFormat:@"Conversion loss: %.2f W", lossW]];
        if (![remainDur isEqualToString:@"--"]) [tipLines addObject:[NSString stringWithFormat:@"Time to full: %@ (%@)", remainDur, remainEta]];
        NSString *tip = [tipLines componentsJoinedByString:@"\n"];
        _pwrBadgeBtn.toolTip = tip;
        _adapterCard.toolTip = tip;
    } else {
        _lastBadgeIsAdapter = NO;
        _pwrBadgeBtn.layer.backgroundColor = [NSColor colorWithSRGBRed:0.14 green:0.46 blue:0.96 alpha:0.90].CGColor;
        [self refreshBatteryBadgeTitle];
        _pwrBadgeBtn.toolTip = [NSString stringWithFormat:@"Click to toggle remaining duration (%@) vs estimated time (%@)", remainDur, remainEta];
        _adapterCard.toolTip = [NSString stringWithFormat:@"Running on battery\nPack voltage: %.2f V\nCurrent: %.2f A", voltV, ampA];
    }

    // Battery bar + mAh
    CGFloat fillW = MAX(4.0, _batTrack.bounds.size.width * ((CGFloat)MIN(100, MAX(0, batPct)) / 100.0));
    _batFill.frame = NSMakeRect(0, 0, fillW, _batTrack.bounds.size.height);
    if (isCharging || batPct >= 35) {
        _batFill.layer.backgroundColor = [NSColor colorWithSRGBRed:0.20 green:0.84 blue:0.46 alpha:1.0].CGColor;
    } else if (batPct >= 15) {
        _batFill.layer.backgroundColor = [NSColor systemOrangeColor].CGColor;
    } else {
        _batFill.layer.backgroundColor = [NSColor systemRedColor].CGColor;
    }
    if (fullMah > 0) {
        _batSubLabel.stringValue = [NSString stringWithFormat:@"%d%%  ·  %d / %d mAh", batPct, curMah, fullMah];
    } else {
        _batSubLabel.stringValue = [NSString stringWithFormat:@"%d%%", batPct];
    }

    // Sparkline history
    NSArray *hist = [d[@"history"] isKindOfClass:[NSArray class]] ? d[@"history"] : @[];
    _sparkline.samples = hist;
    _sparkline.isCharging = isCharging;
    [_sparkline setNeedsDisplay:YES];

    // Power Flow view
    _flowView.externalConnected = externalConnected;
    _flowView.isCharging = isCharging;
    _flowView.fullyCharged = fullyCharged;
    _flowView.adapterDrawW = adapterDraw;
    _flowView.systemLoadW = sysLoad;
    _flowView.batteryPowerW = batPower;
    _flowView.efficiencyLossW = lossW;
    _flowView.screenPowerW = screenW;
    _flowView.screenAvail = screenAvail;
    _flowView.socPowerW = socW;
    _flowView.socAvail = socAvail;
    _flowView.batteryPct = batPct;
    [_flowView setNeedsDisplay:YES];

    // 4 Mini Cards
    _healthValLabel.stringValue = hasHealth ? [NSString stringWithFormat:@"%.1f%%", healthPct] : @"—";
    _healthSubLabel.stringValue = healthTrend.length > 0 ? healthTrend : (designMah > 0 ? [NSString stringWithFormat:@"%d/%d mAh", fullMah, designMah] : @"—");
    _healthCard.toolTip = healthTooltip.length > 0
        ? healthTooltip
        : [NSString stringWithFormat:@"Full charge: %d mAh\nDesign capacity: %d mAh", fullMah, designMah];

    _cyclesValLabel.stringValue = [NSString stringWithFormat:@"%d", cycles];
    _cyclesSubLabel.stringValue = [NSString stringWithFormat:@"of %d max", designCycles > 0 ? designCycles : 1000];

    _tempValLabel.stringValue = hasTemp ? [NSString stringWithFormat:@"%.1f°C", tempC] : @"—";
    _tempSubLabel.stringValue = hasTemp ? @"Battery" : @"Unavailable";

    if (externalConnected && ratedW > 0) {
        _adapterValLabel.stringValue = [NSString stringWithFormat:@"%.0f/%dW", adapterDraw, ratedW];
        if (pdTier > 0) _adapterSubLabel.stringValue = [NSString stringWithFormat:@"PD Tier %d · %.1fW loss", pdTier, lossW];
        else if (lossW >= 0.05) _adapterSubLabel.stringValue = [NSString stringWithFormat:@"%.0fV · %.1fW loss", adV, lossW];
        else _adapterSubLabel.stringValue = [NSString stringWithFormat:@"%.1fV · %.1fA", adV, adA];
    } else if (externalConnected) {
        _adapterValLabel.stringValue = pbFmtW(adapterDraw);
        _adapterSubLabel.stringValue = @"AC Connected";
    } else {
        _adapterValLabel.stringValue = @"Battery";
        _adapterSubLabel.stringValue = (voltV > 0)
            ? [NSString stringWithFormat:@"%.2fV · %.2fA", voltV, ampA]
            : @"Unplugged";
    }
}

- (void)updateEnergyScanning:(BOOL)scanning json:(const char *)jsonUtf8 {
    _energyListView.scanning = scanning;
    _scanEnergyBtn.enabled = !scanning;
    _scanEnergyBtn.title = scanning ? @"Scanning…" : @"Scan";
    if (jsonUtf8 && jsonUtf8[0] != '\0') {
        NSData *data = [NSData dataWithBytes:jsonUtf8 length:strlen(jsonUtf8)];
        NSError *err = nil;
        id obj = [NSJSONSerialization JSONObjectWithData:data options:0 error:&err];
        if (!err && [obj isKindOfClass:[NSArray class]]) {
            _energyListView.rows = (NSArray<NSDictionary *> *)obj;
        }
    }
    [_energyListView setNeedsDisplay:YES];
}

- (void)updateStatesMask:(unsigned int)mask {
    for (int i = 0; i < PBActionCount && i < (int)_tiles.count; i++) {
        BOOL active = ((mask & (1u << i)) != 0);
        _tiles[i].active = active;
    }
}

// ============================================================================
// Native Keep Screen On (IOKit IOPMAssertion — zero child processes)
// ============================================================================
- (BOOL)toggleKeepScreenOn {
    if (_keepScreenOnActive) {
        [self releaseKeepScreenOn];
        return NO;
    }
    IOPMAssertionID aid = 0;
    IOReturn ret = IOPMAssertionCreateWithName(
        kIOPMAssertionTypePreventUserIdleDisplaySleep,
        kIOPMAssertionLevelOn,
        CFSTR("PhoneBox Keep Screen On"),
        &aid);
    if (ret == kIOReturnSuccess) {
        _keepScreenOnAssertion = aid;
        _keepScreenOnActive = YES;
        return YES;
    }
    return NO;
}

- (void)releaseKeepScreenOn {
    if (_keepScreenOnActive) {
        IOPMAssertionRelease(_keepScreenOnAssertion);
        _keepScreenOnAssertion = 0;
        _keepScreenOnActive = NO;
    }
}

- (BOOL)isKeepScreenOn { return _keepScreenOnActive; }

// ============================================================================
// Native Hide Notch (click-through pure-black menu bar backdrop per display)
// ============================================================================
- (BOOL)toggleHideNotch {
    if (_hideNotchActive) {
        [self clearNotchWindows];
        _hideNotchActive = NO;
        return NO;
    }
    _hideNotchActive = YES;
    [self rebuildNotchWindows];
    return YES;
}

- (BOOL)isHideNotch { return _hideNotchActive; }

- (void)screensDidChange:(NSNotification *)note {
    if (_hideNotchActive) [self rebuildNotchWindows];
}

- (void)clearNotchWindows {
    for (NSWindow *w in _notchWindows) {
        [w orderOut:nil];
        [w close];
    }
    [_notchWindows removeAllObjects];
}

- (void)rebuildNotchWindows {
    [self clearNotchWindows];
    if (!_hideNotchActive) return;

    CGFloat fallbackBarH = [NSStatusBar systemStatusBar].thickness;
    if (fallbackBarH <= 0) fallbackBarH = 24.0;

    for (NSScreen *screen in [NSScreen screens]) {
        CGFloat barH = fallbackBarH;
        if (@available(macOS 12.0, *)) {
            if (screen.safeAreaInsets.top > 0) barH = screen.safeAreaInsets.top;
        }
        CGFloat topBand = NSMaxY(screen.frame) - NSMaxY(screen.visibleFrame);
        if (topBand > barH && topBand <= 64.0) barH = topBand;

        NSRect frame = NSMakeRect(screen.frame.origin.x,
                                  NSMaxY(screen.frame) - barH,
                                  screen.frame.size.width,
                                  barH);
        NSWindow *w = [[NSWindow alloc] initWithContentRect:frame
                                                  styleMask:NSWindowStyleMaskBorderless
                                                    backing:NSBackingStoreBuffered
                                                      defer:NO];
        w.backgroundColor = [NSColor blackColor];
        w.opaque = YES;
        w.hasShadow = NO;
        w.ignoresMouseEvents = YES;
        w.releasedWhenClosed = NO;
        w.level = (NSWindowLevel)(kCGMainMenuWindowLevel - 1);
        w.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces
                             | NSWindowCollectionBehaviorStationary
                             | NSWindowCollectionBehaviorIgnoresCycle;
        [w orderFrontRegardless];
        [_notchWindows addObject:w];
    }
}

// ============================================================================
// Native Clean Screen (fullscreen pure-black overlay on every display)
// ============================================================================
- (BOOL)toggleCleanScreen {
    if (_cleanScreenActive) {
        [self stopCleanScreen];
        return NO;
    }
    _cleanScreenActive = YES;
    __weak typeof(self) weakSelf = self;

    for (NSScreen *screen in [NSScreen screens]) {
        PBCleanScreenWindow *w = [[PBCleanScreenWindow alloc] initWithContentRect:screen.frame
                                                                        styleMask:NSWindowStyleMaskBorderless
                                                                          backing:NSBackingStoreBuffered
                                                                            defer:NO];
        w.backgroundColor = [NSColor blackColor];
        w.opaque = YES;
        w.hasShadow = NO;
        w.releasedWhenClosed = NO;
        w.level = NSScreenSaverWindowLevel;
        w.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces
                             | NSWindowCollectionBehaviorFullScreenAuxiliary;
        w.onExitRequested = ^{ [weakSelf stopCleanScreen]; };

        if ([screen isEqual:[NSScreen mainScreen]]) {
            NSTextField *hint = [NSTextField labelWithString:@"Clean Screen Mode  ·  Press Esc 3× to exit"];
            hint.frame = NSMakeRect(0, 36.0, screen.frame.size.width, 22.0);
            hint.alignment = NSTextAlignmentCenter;
            hint.font = [NSFont systemFontOfSize:13.0 weight:NSFontWeightMedium];
            hint.textColor = [NSColor colorWithWhite:1.0 alpha:0.18];
            [w.contentView addSubview:hint];
        }

        [w makeKeyAndOrderFront:nil];
        [_cleanScreenWindows addObject:w];
    }
    [NSApp activateIgnoringOtherApps:YES];
    [NSCursor hide];
    return YES;
}

- (void)stopCleanScreen {
    if (!_cleanScreenActive) return;
    _cleanScreenActive = NO;
    [NSCursor unhide];
    for (NSWindow *w in _cleanScreenWindows) {
        [w orderOut:nil];
        [w close];
    }
    [_cleanScreenWindows removeAllObjects];
}

- (BOOL)isCleanScreen { return _cleanScreenActive; }

// ============================================================================
// Native Clean Keyboard (global CGEventTap if permitted + modal Unlock HUD)
// ============================================================================
- (BOOL)toggleCleanKeyboard {
    if (_cleanKeyboardActive) {
        [self stopCleanKeyboard];
        return NO;
    }
    _cleanKeyboardActive = YES;

    BOOL tapInstalled = NO;
    CGEventMask mask = CGEventMaskBit(kCGEventKeyDown) | CGEventMaskBit(kCGEventKeyUp) | CGEventMaskBit(kCGEventFlagsChanged);
    _keyboardTap = CGEventTapCreate(kCGSessionEventTap,
                                    kCGHeadInsertEventTap,
                                    kCGEventTapOptionDefault,
                                    mask,
                                    pbKeyboardTapCallback,
                                    &_keyboardTap);
    if (_keyboardTap) {
        _keyboardTapSource = CFMachPortCreateRunLoopSource(kCFAllocatorDefault, _keyboardTap, 0);
        CFRunLoopAddSource(CFRunLoopGetMain(), _keyboardTapSource, kCFRunLoopCommonModes);
        CGEventTapEnable(_keyboardTap, true);
        tapInstalled = YES;
    }

    NSScreen *screen = [NSScreen mainScreen] ?: [[NSScreen screens] firstObject];
    CGFloat pw = 360.0;
    CGFloat ph = tapInstalled ? 144.0 : 168.0;
    NSRect frame = screen
        ? NSMakeRect(NSMidX(screen.frame) - pw * 0.5, NSMidY(screen.frame) - ph * 0.5, pw, ph)
        : NSMakeRect(200, 200, pw, ph);

    PBCleanKeyboardPanel *panel = [[PBCleanKeyboardPanel alloc] initWithContentRect:frame
                                                                          styleMask:(NSWindowStyleMaskTitled | NSWindowStyleMaskFullSizeContentView)
                                                                            backing:NSBackingStoreBuffered
                                                                              defer:NO];
    panel.titleVisibility = NSWindowTitleHidden;
    panel.titlebarAppearsTransparent = YES;
    panel.level = NSFloatingWindowLevel;
    panel.releasedWhenClosed = NO;
    panel.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces | NSWindowCollectionBehaviorFullScreenAuxiliary;

    NSView *bg = nil;
#if defined(__MAC_26_0)
    if (@available(macOS 26.0, *)) {
        NSGlassEffectView *glassHud = [[NSGlassEffectView alloc] initWithFrame:NSMakeRect(0, 0, pw, ph)];
        glassHud.style = NSGlassEffectViewStyleRegular;
        glassHud.cornerRadius = 18.0;
        NSView *inner = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, pw, ph)];
        glassHud.contentView = inner;
        panel.contentView = glassHud;
        bg = inner;
    }
#endif
    if (!bg) {
        NSVisualEffectView *vev = [[NSVisualEffectView alloc] initWithFrame:NSMakeRect(0, 0, pw, ph)];
        vev.material = NSVisualEffectMaterialHUDWindow;
        vev.blendingMode = NSVisualEffectBlendingModeBehindWindow;
        vev.state = NSVisualEffectStateActive;
        panel.contentView = vev;
        bg = vev;
    }

    NSTextField *title = [NSTextField labelWithString:@"Keyboard Cleaning Mode"];
    title.frame = NSMakeRect(20, ph - 44, pw - 40, 22);
    title.alignment = NSTextAlignmentCenter;
    title.font = [NSFont systemFontOfSize:15.0 weight:NSFontWeightSemibold];
    [bg addSubview:title];

    NSString *subText = tapInstalled
        ? @"Keyboard input is locked. Wipe safely, then click Unlock."
        : @"Keys are absorbed in this window. Grant Accessibility to PhoneBox to block global shortcuts too.";
    NSTextField *sub = [NSTextField wrappingLabelWithString:subText];
    sub.frame = NSMakeRect(20, 56, pw - 40, tapInstalled ? 36 : 58);
    sub.alignment = NSTextAlignmentCenter;
    sub.font = [NSFont systemFontOfSize:12.0];
    sub.textColor = [NSColor secondaryLabelColor];
    [bg addSubview:sub];

    NSButton *unlock = [NSButton buttonWithTitle:@"Unlock Keyboard" target:self action:@selector(unlockKeyboardClicked:)];
    unlock.frame = NSMakeRect((pw - 150) * 0.5, 16, 150, 32);
    unlock.bezelStyle = NSBezelStyleRounded;
    unlock.keyEquivalent = @"";
    [bg addSubview:unlock];

    _cleanKeyboardPanel = panel;
    [panel makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];
    return YES;
}

- (void)unlockKeyboardClicked:(id)sender { [self stopCleanKeyboard]; }

- (void)stopCleanKeyboard {
    if (!_cleanKeyboardActive) return;
    _cleanKeyboardActive = NO;
    if (_keyboardTap) {
        CGEventTapEnable(_keyboardTap, false);
        if (_keyboardTapSource) {
            CFRunLoopRemoveSource(CFRunLoopGetMain(), _keyboardTapSource, kCFRunLoopCommonModes);
            CFRelease(_keyboardTapSource);
            _keyboardTapSource = NULL;
        }
        CFRelease(_keyboardTap);
        _keyboardTap = NULL;
    }
    if (_cleanKeyboardPanel) {
        [_cleanKeyboardPanel orderOut:nil];
        [_cleanKeyboardPanel close];
        _cleanKeyboardPanel = nil;
    }
}

- (BOOL)isCleanKeyboard { return _cleanKeyboardActive; }

- (void)shutdown {
    [[NSNotificationCenter defaultCenter] removeObserver:self];
    [self closePopover];
    [self releaseKeepScreenOn];
    [self clearNotchWindows];
    [self stopCleanScreen];
    [self stopCleanKeyboard];
    _hideNotchActive = NO;
    [_barView removeFromSuperview];
    _barView = nil;
}

@end

// ============================================================================
// Exported C ABI for MacMenuBar.cs / MacQuickActions.cs
// ============================================================================
__attribute__((visibility("default")))
void *phonebox_statusbar_create(void *nsStatusItem, void *nsContextMenu,
                                PBActionCallback onAction,
                                PBPopoverOpenCallback onPopoverOpen,
                                PBSimpleCallback onOpenSettings,
                                PBSimpleCallback onEnergyScan) {
    @autoreleasepool {
        if (!nsStatusItem) return NULL;
        NSStatusItem *item = (__bridge NSStatusItem *)nsStatusItem;
        NSMenu *menu = nsContextMenu ? (__bridge NSMenu *)nsContextMenu : nil;
        PBStatusBarController *ctrl = [[PBStatusBarController alloc] initWithStatusItem:item
                                                                            contextMenu:menu
                                                                               onAction:onAction
                                                                          onPopoverOpen:onPopoverOpen
                                                                         onOpenSettings:onOpenSettings
                                                                           onEnergyScan:onEnergyScan];
        return (__bridge_retained void *)ctrl;
    }
}

__attribute__((visibility("default")))
void phonebox_statusbar_update_stats(void *handle, int showStats, int phoneConnected,
                                     const char *netUp, const char *netDown,
                                     const char *ssdPct, const char *memPct, const char *cpuPct,
                                     const char *powerVal, const char *powerLabel, int isCharging,
                                     const char *uptimeText,
                                     const char *phoneStatus, const char *detailLine, const char *powerFooter) {
    if (!handle) return;
    @autoreleasepool {
        PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
        [ctrl updateStatsShow:(showStats != 0)
               phoneConnected:(phoneConnected != 0)
                        netUp:netUp
                      netDown:netDown
                       ssdPct:ssdPct
                       memPct:memPct
                       cpuPct:cpuPct
                     powerVal:powerVal
                   powerLabel:powerLabel
                   isCharging:(isCharging != 0)
                   uptimeText:uptimeText
                  phoneStatus:phoneStatus
                   detailLine:detailLine
                  powerFooter:powerFooter];
    }
}

__attribute__((visibility("default")))
void phonebox_statusbar_update_power_json(void *handle, const char *jsonUtf8) {
    if (!handle) return;
    @autoreleasepool {
        PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
        [ctrl updatePowerJson:jsonUtf8];
    }
}

__attribute__((visibility("default")))
void phonebox_statusbar_update_energy_apps_async(void *handle, int scanning, const char *jsonUtf8) {
    if (!handle) return;
    PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
    __weak PBStatusBarController *weakCtrl = ctrl;
    NSString *copy = jsonUtf8 ? [NSString stringWithUTF8String:jsonUtf8] : nil;
    dispatch_async(dispatch_get_main_queue(), ^{
        [weakCtrl updateEnergyScanning:(scanning != 0) json:(copy ? copy.UTF8String : NULL)];
    });
}

__attribute__((visibility("default")))
int phonebox_statusbar_is_power_tab_active(void *handle) {
    if (!handle) return 0;
    PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
    return ctrl.activeTab == 1 ? 1 : 0;
}

__attribute__((visibility("default")))
void phonebox_statusbar_update_states(void *handle, unsigned int activeMask) {
    if (!handle) return;
    @autoreleasepool {
        PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
        [ctrl updateStatesMask:activeMask];
    }
}

__attribute__((visibility("default")))
void phonebox_statusbar_update_states_async(void *handle, unsigned int activeMask) {
    if (!handle) return;
    PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
    __weak PBStatusBarController *weakCtrl = ctrl;
    dispatch_async(dispatch_get_main_queue(), ^{
        [weakCtrl updateStatesMask:activeMask];
    });
}

__attribute__((visibility("default")))
int phonebox_statusbar_is_popover_open(void *handle) {
    if (!handle) return 0;
    PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
    return ctrl.popoverOpen ? 1 : 0;
}

__attribute__((visibility("default")))
void phonebox_statusbar_close_popover(void *handle) {
    if (!handle) return;
    @autoreleasepool {
        PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
        [ctrl closePopover];
    }
}

__attribute__((visibility("default")))
int phonebox_statusbar_toggle_keep_screen_on(void *handle) {
    if (!handle) return 0;
    @autoreleasepool {
        PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
        return [ctrl toggleKeepScreenOn] ? 1 : 0;
    }
}

__attribute__((visibility("default")))
int phonebox_statusbar_get_keep_screen_on(void *handle) {
    if (!handle) return 0;
    PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
    return [ctrl isKeepScreenOn] ? 1 : 0;
}

__attribute__((visibility("default")))
int phonebox_statusbar_toggle_hide_notch(void *handle) {
    if (!handle) return 0;
    @autoreleasepool {
        PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
        return [ctrl toggleHideNotch] ? 1 : 0;
    }
}

__attribute__((visibility("default")))
int phonebox_statusbar_get_hide_notch(void *handle) {
    if (!handle) return 0;
    PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
    return [ctrl isHideNotch] ? 1 : 0;
}

__attribute__((visibility("default")))
int phonebox_statusbar_toggle_clean_screen(void *handle) {
    if (!handle) return 0;
    @autoreleasepool {
        PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
        return [ctrl toggleCleanScreen] ? 1 : 0;
    }
}

__attribute__((visibility("default")))
int phonebox_statusbar_get_clean_screen(void *handle) {
    if (!handle) return 0;
    PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
    return [ctrl isCleanScreen] ? 1 : 0;
}

__attribute__((visibility("default")))
int phonebox_statusbar_toggle_clean_keyboard(void *handle) {
    if (!handle) return 0;
    @autoreleasepool {
        PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
        return [ctrl toggleCleanKeyboard] ? 1 : 0;
    }
}

__attribute__((visibility("default")))
int phonebox_statusbar_get_clean_keyboard(void *handle) {
    if (!handle) return 0;
    PBStatusBarController *ctrl = (__bridge PBStatusBarController *)handle;
    return [ctrl isCleanKeyboard] ? 1 : 0;
}

__attribute__((visibility("default")))
int phonebox_statusbar_is_low_power_mode(void) {
    @autoreleasepool {
        NSProcessInfo *pi = [NSProcessInfo processInfo];
        if ([pi respondsToSelector:@selector(isLowPowerModeEnabled)]) {
            return [pi isLowPowerModeEnabled] ? 1 : 0;
        }
        return 0;
    }
}

__attribute__((visibility("default")))
int phonebox_statusbar_is_dark_mode(void) {
    @autoreleasepool {
        CFPreferencesAppSynchronize(kCFPreferencesAnyApplication);
        CFPropertyListRef val = CFPreferencesCopyAppValue(CFSTR("AppleInterfaceStyle"), kCFPreferencesAnyApplication);
        if (!val) return 0;
        BOOL dark = (CFGetTypeID(val) == CFStringGetTypeID()) &&
                    (CFStringCompare((CFStringRef)val, CFSTR("Dark"), kCFCompareCaseInsensitive) == kCFCompareEqualTo);
        CFRelease(val);
        return dark ? 1 : 0;
    }
}

__attribute__((visibility("default")))
int phonebox_statusbar_read_bool_pref(const char *domain, const char *key, int defaultVal) {
    if (!key) return defaultVal;
    @autoreleasepool {
        CFStringRef dom = (domain && domain[0] != '\0')
            ? CFStringCreateWithCString(kCFAllocatorDefault, domain, kCFStringEncodingUTF8)
            : kCFPreferencesAnyApplication;
        CFStringRef k = CFStringCreateWithCString(kCFAllocatorDefault, key, kCFStringEncodingUTF8);
        if (!k) {
            if (dom != kCFPreferencesAnyApplication && dom) CFRelease(dom);
            return defaultVal;
        }
        CFPreferencesAppSynchronize(dom);
        CFPropertyListRef val = CFPreferencesCopyAppValue(k, dom);
        int result = defaultVal;
        if (val) {
            CFTypeID tid = CFGetTypeID(val);
            if (tid == CFBooleanGetTypeID()) {
                result = CFBooleanGetValue((CFBooleanRef)val) ? 1 : 0;
            } else if (tid == CFNumberGetTypeID()) {
                int num = 0;
                if (CFNumberGetValue((CFNumberRef)val, kCFNumberIntType, &num)) result = num != 0 ? 1 : 0;
            } else if (tid == CFStringGetTypeID()) {
                NSString *s = (__bridge NSString *)val;
                result = ([s isEqualToString:@"1"] || [s caseInsensitiveCompare:@"true"] == NSOrderedSame) ? 1 : 0;
            }
            CFRelease(val);
        }
        CFRelease(k);
        if (dom != kCFPreferencesAnyApplication && dom) CFRelease(dom);
        return result;
    }
}

__attribute__((visibility("default")))
int phonebox_statusbar_lock_screen(void) {
    void *lib = dlopen("/System/Library/PrivateFrameworks/login.framework/Versions/Current/login", RTLD_LAZY);
    if (!lib) return 0;
    typedef void (*SACLockFn)(void);
    SACLockFn fn = (SACLockFn)dlsym(lib, "SACLockScreenImmediate");
    if (!fn) {
        dlclose(lib);
        return 0;
    }
    fn();
    return 1;
}

__attribute__((visibility("default")))
int phonebox_statusbar_confirm_empty_trash(void) {
    @autoreleasepool {
        [NSApp activateIgnoringOtherApps:YES];
        NSAlert *alert = [[NSAlert alloc] init];
        alert.alertStyle = NSAlertStyleWarning;
        alert.messageText = @"Empty the Trash?";
        alert.informativeText = @"Items in the Trash will be permanently erased. This cannot be undone.";
        [alert addButtonWithTitle:@"Empty Trash"];
        [alert addButtonWithTitle:@"Cancel"];
        NSModalResponse resp = [alert runModal];
        return (resp == NSAlertFirstButtonReturn) ? 1 : 0;
    }
}

__attribute__((visibility("default")))
void phonebox_statusbar_destroy(void *handle) {
    if (!handle) return;
    @autoreleasepool {
        PBStatusBarController *ctrl = (__bridge_transfer PBStatusBarController *)handle;
        [ctrl shutdown];
    }
}
