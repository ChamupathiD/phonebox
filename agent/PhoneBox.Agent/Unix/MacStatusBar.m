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

// ============================================================================
// Compact 2-line macOS menu bar stats view (Net Up/Down, SSD, MEM, CPU)
// ============================================================================
@interface PBStatusBarView : NSView
@property (nonatomic, assign) BOOL showStats;
@property (nonatomic, assign) BOOL phoneConnected;
@property (nonatomic, copy) NSString *netUp;
@property (nonatomic, copy) NSString *netDown;
@property (nonatomic, copy) NSString *ssdPct;
@property (nonatomic, copy) NSString *memPct;
@property (nonatomic, copy) NSString *cpuPct;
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

// Pass all mouse events straight through to the owning NSStatusBarButton.
- (NSView *)hitTest:(NSPoint)point {
    return nil;
}

- (BOOL)hasAnyMetric {
    return _showStats && (_netUp.length > 0 || _netDown.length > 0 || _ssdPct.length > 0 || _memPct.length > 0 || _cpuPct.length > 0);
}

- (CGFloat)preferredWidth {
    if (![self hasAnyMetric]) return 28.0;
    CGFloat w = 12.0; // left padding + tiny status dot
    if (_netUp.length > 0 || _netDown.length > 0) w += 64.0;
    if (_ssdPct.length > 0) w += 36.0;
    if (_memPct.length > 0) w += 36.0;
    if (_cpuPct.length > 0) w += 36.0;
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

    void (^drawCol)(NSString *, NSString *) = ^(NSString *val, NSString *lbl) {
        if (val.length == 0) return;
        CGFloat colW = 34.0;
        [val drawInRect:NSMakeRect(x, topY - 0.5, colW, 12.0) withAttributes:pctAttr];
        [lbl drawInRect:NSMakeRect(x, botY + 1.0, colW, 10.0) withAttributes:lblAttr];
        x += colW + 2.0;
    };

    drawCol(_ssdPct, @"SSD");
    drawCol(_memPct, @"MEM");
    drawCol(_cpuPct, @"CPU");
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

    // Swap eye/eye.slash dynamically for Hide Desktop Files (action 9)
    if (_actionId == 9) {
        NSString *sym = _active ? @"eye.slash.fill" : @"eye.fill";
        _iconView.image = pbSymbolImage(sym, @"eye", 19.0, NSFontWeightMedium);
    }
}

- (void)mouseEntered:(NSEvent *)event {
    _hovered = YES;
    [self updateAppearance];
}

- (void)mouseExited:(NSEvent *)event {
    _hovered = NO;
    _pressed = NO;
    [self updateAppearance];
}

- (void)mouseDown:(NSEvent *)event {
    _pressed = YES;
    [self updateAppearance];
}

- (void)mouseUp:(NSEvent *)event {
    NSPoint p = [self convertPoint:event.locationInWindow fromView:nil];
    BOOL inside = NSPointInRect(p, self.bounds);
    _pressed = NO;
    [self updateAppearance];
    if (inside && self.onTap) {
        self.onTap(_actionId);
    }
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
        if (_escCount >= 3 && self.onExitRequested) {
            self.onExitRequested();
        }
        return;
    }
    if ((event.modifierFlags & NSEventModifierFlagCommand) &&
        ([[event.charactersIgnoringModifiers lowercaseString] isEqualToString:@"q"] ||
         [[event.charactersIgnoringModifiers lowercaseString] isEqualToString:@"w"])) {
        if (self.onExitRequested) self.onExitRequested();
        return;
    }
    // Swallow all other keys cleanly while wiping the screen.
}

- (void)mouseDown:(NSEvent *)event { /* absorb accidental wipes */ }
- (void)rightMouseDown:(NSEvent *)event { /* absorb accidental wipes */ }
@end

// ============================================================================
// Clean Keyboard HUD Panel (mouse-clickable Unlock + optional CGEventTap)
// ============================================================================
@interface PBCleanKeyboardPanel : NSPanel
@property (nonatomic, copy) void (^onUnlock)(void);
@end

@implementation PBCleanKeyboardPanel
- (BOOL)canBecomeKeyWindow { return YES; }
- (void)keyDown:(NSEvent *)event { /* swallow all local keystrokes */ }
- (void)flagsChanged:(NSEvent *)event { /* swallow modifier keys */ }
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
        return NULL; // swallow keyboard events while keyboard cleaning mode is active
    }
    return event;
}

// ============================================================================
// Main Controller: owns StatusBarView, NSPopover, and macOS Overlays/Assertions
// ============================================================================
@interface PBStatusBarController : NSObject <NSPopoverDelegate>
@property (nonatomic, strong) NSStatusItem *statusItem;
@property (nonatomic, strong) NSMenu *contextMenu;
@property (nonatomic, assign) PBActionCallback onAction;
@property (nonatomic, assign) PBPopoverOpenCallback onPopoverOpen;
@property (nonatomic, assign) PBSimpleCallback onOpenSettings;
@property (nonatomic, assign) BOOL popoverOpen;
@end

@implementation PBStatusBarController {
    PBStatusBarView *_barView;
    NSPopover *_popover;
    NSView *_statusDot;
    NSTextField *_phoneStatusLabel;
    NSTextField *_detailStatsLabel;
    NSMutableArray<PBQuickTile *> *_tiles;
    id _outsideClickMonitor;

    // Native state for cached stats diffing
    BOOL _lastShowStats;
    BOOL _lastPhoneConnected;
    NSString *_lastNetUp;
    NSString *_lastNetDown;
    NSString *_lastSsdPct;
    NSString *_lastMemPct;
    NSString *_lastCpuPct;
    NSString *_lastPhoneStatus;
    NSString *_lastDetailLine;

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

- (instancetype)initWithStatusItem:(NSStatusItem *)item
                       contextMenu:(NSMenu *)menu
                          onAction:(PBActionCallback)onAction
                     onPopoverOpen:(PBPopoverOpenCallback)onPopoverOpen
                    onOpenSettings:(PBSimpleCallback)onOpenSettings {
    self = [super init];
    if (self) {
        _statusItem = item;
        _contextMenu = menu;
        _onAction = onAction;
        _onPopoverOpen = onPopoverOpen;
        _onOpenSettings = onOpenSettings;
        _tiles = [NSMutableArray arrayWithCapacity:PBActionCount];
        _notchWindows = [NSMutableArray array];
        _cleanScreenWindows = [NSMutableArray array];

        // Configure NSStatusItem button for custom view + Left/Right click handling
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
    CGFloat width = 456.0;
    CGFloat height = 368.0;

    NSViewController *vc = [[NSViewController alloc] init];
    NSView *root = nil;

#if defined(__MAC_26_0)
    if (@available(macOS 26.0, *)) {
        // Native macOS Liquid Glass backdrop + batched glass container for all 15 circular tiles.
        NSGlassEffectView *outerGlass = [[NSGlassEffectView alloc] initWithFrame:NSMakeRect(0, 0, width, height)];
        outerGlass.style = NSGlassEffectViewStyleRegular;
        outerGlass.cornerRadius = 20.0;
        NSGlassEffectContainerView *container = [[NSGlassEffectContainerView alloc] initWithFrame:NSMakeRect(0, 0, width, height)];
        container.spacing = 12.0;
        NSView *inner = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, width, height)];
        container.contentView = inner;
        outerGlass.contentView = container;
        vc.view = outerGlass;
        root = inner;
    }
#endif
    if (!root) {
        NSVisualEffectView *vev = [[NSVisualEffectView alloc] initWithFrame:NSMakeRect(0, 0, width, height)];
        vev.material = NSVisualEffectMaterialPopover;
        vev.blendingMode = NSVisualEffectBlendingModeBehindWindow;
        vev.state = NSVisualEffectStateActive;
        vc.view = vev;
        root = vev;
    }

    // Header bar (top 48px)
    CGFloat y = height - 34.0;
    _statusDot = [[NSView alloc] initWithFrame:NSMakeRect(18.0, y + 6.0, 8.0, 8.0)];
    _statusDot.wantsLayer = YES;
    _statusDot.layer.cornerRadius = 4.0;
    _statusDot.layer.backgroundColor = [NSColor secondaryLabelColor].CGColor;
    [root addSubview:_statusDot];

    NSTextField *brand = [NSTextField labelWithString:@"PhoneBox"];
    brand.frame = NSMakeRect(32.0, y + 1.0, 80.0, 18.0);
    brand.font = [NSFont systemFontOfSize:13.0 weight:NSFontWeightSemibold];
    brand.textColor = [NSColor labelColor];
    [root addSubview:brand];

    _phoneStatusLabel = [NSTextField labelWithString:@"Waiting for phone…"];
    _phoneStatusLabel.frame = NSMakeRect(108.0, y + 2.0, 250.0, 16.0);
    _phoneStatusLabel.font = [NSFont systemFontOfSize:11.5 weight:NSFontWeightRegular];
    _phoneStatusLabel.textColor = [NSColor secondaryLabelColor];
    _phoneStatusLabel.lineBreakMode = NSLineBreakByTruncatingTail;
    [root addSubview:_phoneStatusLabel];

    NSButton *settingsBtn = [self makeHeaderButtonWithFrame:NSMakeRect(width - 74.0, y - 2.0, 26.0, 24.0)
                                                     symbol:@"gearshape"
                                                    tooltip:@"Open PhoneBox Settings"
                                                     action:@selector(openSettingsClicked:)];
    [root addSubview:settingsBtn];

    NSButton *menuBtn = [self makeHeaderButtonWithFrame:NSMakeRect(width - 44.0, y - 2.0, 26.0, 24.0)
                                                 symbol:@"ellipsis.circle"
                                                tooltip:@"PhoneBox Menu"
                                                 action:@selector(moreMenuClicked:)];
    [root addSubview:menuBtn];

    // Subtle live metrics strip
    _detailStatsLabel = [NSTextField labelWithString:@"CPU —  ·  MEM —  ·  SSD —"];
    _detailStatsLabel.frame = NSMakeRect(18.0, height - 60.0, width - 36.0, 16.0);
    _detailStatsLabel.font = [NSFont monospacedDigitSystemFontOfSize:11.0 weight:NSFontWeightRegular];
    _detailStatsLabel.textColor = [NSColor secondaryLabelColor];
    _detailStatsLabel.lineBreakMode = NSLineBreakByTruncatingTail;
    [root addSubview:_detailStatsLabel];

    NSBox *sep = [[NSBox alloc] initWithFrame:NSMakeRect(16.0, height - 69.0, width - 32.0, 1.0)];
    sep.boxType = NSBoxSeparator;
    [root addSubview:sep];

    // 5x3 Quick-Actions Grid
    CGFloat gridLeft = 18.0;
    CGFloat tileW = 84.0;
    CGFloat tileH = 84.0;
    CGFloat rowStep = 94.0;
    CGFloat firstRowY = height - 80.0 - tileH;

    __weak typeof(self) weakSelf = self;
    for (int i = 0; i < PBActionCount; i++) {
        int row = i / 5;
        int col = i % 5;
        NSRect tileFrame = NSMakeRect(gridLeft + col * tileW, firstRowY - row * rowStep, tileW, tileH);
        PBQuickTile *tile = [[PBQuickTile alloc] initWithFrame:tileFrame actionId:i spec:kActionSpecs[i]];
        tile.onTap = ^(int aid) {
            PBStatusBarController *strongSelf = weakSelf;
            if (!strongSelf) return;
            // Close popover right away for actions that sleep/lock/launch fullscreen overlays
            if (aid == 0 || aid == 4 || aid == 6 || aid == 7 || aid == 8 || aid == 13) {
                [strongSelf closePopover];
            }
            if (strongSelf.onAction) strongSelf.onAction(aid);
        };
        [root addSubview:tile];
        [_tiles addObject:tile];
    }

    _popover = [[NSPopover alloc] init];
    _popover.contentViewController = vc;
    _popover.contentSize = NSMakeSize(width, height);
    _popover.behavior = NSPopoverBehaviorTransient;
    _popover.animates = YES;
    _popover.delegate = self;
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
    if (_popover.isShown) {
        [self closePopover];
    } else {
        [self openPopover];
    }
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

static NSString *pbOptStr(const char *s) {
    return (s && s[0] != '\0') ? [NSString stringWithUTF8String:s] : @"";
}

- (void)updateStatsShow:(BOOL)showStats
         phoneConnected:(BOOL)phoneConnected
                  netUp:(const char *)netUp
                netDown:(const char *)netDown
                 ssdPct:(const char *)ssdPct
                 memPct:(const char *)memPct
                 cpuPct:(const char *)cpuPct
            phoneStatus:(const char *)phoneStatus
             detailLine:(const char *)detailLine {
    NSString *up = pbOptStr(netUp);
    NSString *dn = pbOptStr(netDown);
    NSString *ssd = pbOptStr(ssdPct);
    NSString *mem = pbOptStr(memPct);
    NSString *cpu = pbOptStr(cpuPct);
    NSString *ps = pbOptStr(phoneStatus);
    NSString *dl = pbOptStr(detailLine);

    BOOL barChanged = (showStats != _lastShowStats)
        || (phoneConnected != _lastPhoneConnected)
        || ![up isEqualToString:(_lastNetUp ?: @"")]
        || ![dn isEqualToString:(_lastNetDown ?: @"")]
        || ![ssd isEqualToString:(_lastSsdPct ?: @"")]
        || ![mem isEqualToString:(_lastMemPct ?: @"")]
        || ![cpu isEqualToString:(_lastCpuPct ?: @"")];

    if (barChanged) {
        _lastShowStats = showStats;
        _lastPhoneConnected = phoneConnected;
        _lastNetUp = up;
        _lastNetDown = dn;
        _lastSsdPct = ssd;
        _lastMemPct = mem;
        _lastCpuPct = cpu;

        _barView.showStats = showStats;
        _barView.phoneConnected = phoneConnected;
        _barView.netUp = up;
        _barView.netDown = dn;
        _barView.ssdPct = ssd;
        _barView.memPct = mem;
        _barView.cpuPct = cpu;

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
        if (dl.length > 0 && ![dl isEqualToString:(_lastDetailLine ?: @"")]) {
            _lastDetailLine = dl;
            _detailStatsLabel.stringValue = dl;
        }
    }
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
        // Sit right behind the macOS menu bar while staying off fullscreen video spaces.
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
    unlock.keyEquivalent = @""; // mouse-only so wiping Enter/Space never unlocks accidentally
    [bg addSubview:unlock];

    _cleanKeyboardPanel = panel;
    [panel makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];
    return YES;
}

- (void)unlockKeyboardClicked:(id)sender {
    [self stopCleanKeyboard];
}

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
                                PBSimpleCallback onOpenSettings) {
    @autoreleasepool {
        if (!nsStatusItem) return NULL;
        NSStatusItem *item = (__bridge NSStatusItem *)nsStatusItem;
        NSMenu *menu = nsContextMenu ? (__bridge NSMenu *)nsContextMenu : nil;
        PBStatusBarController *ctrl = [[PBStatusBarController alloc] initWithStatusItem:item
                                                                            contextMenu:menu
                                                                               onAction:onAction
                                                                          onPopoverOpen:onPopoverOpen
                                                                         onOpenSettings:onOpenSettings];
        return (__bridge_retained void *)ctrl;
    }
}

__attribute__((visibility("default")))
void phonebox_statusbar_update_stats(void *handle, int showStats, int phoneConnected,
                                     const char *netUp, const char *netDown,
                                     const char *ssdPct, const char *memPct, const char *cpuPct,
                                     const char *phoneStatus, const char *detailLine) {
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
                  phoneStatus:phoneStatus
                   detailLine:detailLine];
    }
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
    // Dispatch onto the main queue safely so background toggle workers update tile highlights immediately.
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
