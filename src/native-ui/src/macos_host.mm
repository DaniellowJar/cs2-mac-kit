#import <AppKit/AppKit.h>
#import <Foundation/Foundation.h>
#import <WebKit/WebKit.h>

#include "cs2_webkit_host.h"

// Provided by the cohtml shim when it is linked into the same image. The
// standalone probe links only the host, so these are resolved weakly.
extern "C" int cs2_cohtml_dispatch_event(const char *name, const char *args_json);
extern "C" void cs2_cohtml_call(const char *name, const char *args_json, int request_id);
extern "C" void cs2_cohtml_on_page_ready(void);

#include <dispatch/dispatch.h>
#include <limits.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string>
#include <vector>

struct UiRuntime;
extern "C" UiRuntime *cs2_ui_create(uint32_t width, uint32_t height);
extern "C" void cs2_ui_destroy(UiRuntime *runtime);
extern "C" bool cs2_ui_resize(UiRuntime *runtime, uint32_t width, uint32_t height);
extern "C" bool cs2_ui_enqueue_event(UiRuntime *runtime, const char *name, const char *payload);

static const char *kSchemeName = "assetdb";

// The shipped bundle's engine runtime is driven natively here. Only the
// primitives are provided; the bundle installs its own event/trigger layer on
// top of them (it checks engine.isAttached and wraps these).
static NSString *const kEngineBridge = @
    "(() => {const bridge = { isAttached: true, AddOrRemoveOnHandler(name, fn, ctx, add) { if (add === false) return bridge.RemoveOnHandler(name, fn, ctx); const lis"
    "t = bridge.events[name] || []; if (!list.some(x => x.code === fn && x.context === ctx)) { list.push({code: fn, context: ctx}); bridge.events[name] = list; } }, "
    "RemoveOnHandler(name, fn, ctx) { const list = (bridge.events[name] || []).filter(x => x.code !== fn || x.context !== ctx); if (list.length) bridge.events[name] "
    "= list; else delete bridge.events[name]; }, TriggerEvent(name, ...args) { if (typeof name === 'string' && (name.endsWith('.subscribe') || name.endsWith('.subscr"
    "ibeMapEntry'))) { if (bridge._sub(name, args)) return true; window.webkit.messageHandlers.cs2.postMessage({type: 'event', name, args}); return true; } for (cons"
    "t {code, context} of (bridge.events[name] || []).slice()) { try { code.apply(context || bridge, args); } catch (e) { window.webkit.messageHandlers.cs2.postMessa"
    "ge({type: 'error', message: String(e && e.stack || e)}); } } window.webkit.messageHandlers.cs2.postMessage({type: 'event', name: String(name), args}); return tr"
    "ue; }, _sub(name, args) { let r = null; try { const x = new XMLHttpRequest(); x.open('GET', 'cs2bind://s?e=' + encodeURIComponent(name) + '&a=' + encodeURICompo"
    "nent(JSON.stringify(args)), false); x.send(); r = JSON.parse(x.responseText); } catch (e) { return false; } if (!r || !(r.n > 0)) return false; for (const [n, a"
    "] of r.u) bridge._nativeTrigger(n, a); for (const {code, context} of (bridge.events[name] || []).slice()) { try { code.apply(context || bridge, args); } catch ("
    "e) {} } return true; }, _nativeTrigger(name, args) { const a = Array.isArray(args) ? args : (args == null ? [] : [args]); for (const {code, context} of (bridge."
    "events[name] || []).slice()) { try { code.apply(context || bridge, a); } catch (e) { window.webkit.messageHandlers.cs2.postMessage({type: 'error', message: Stri"
    "ng(e && e.stack || e)}); } } }, SendMessage(name, requestId, ...args) { window.webkit.messageHandlers.cs2.postMessage({type: 'call', name: String(name), request"
    "Id, args}); }, _Result(requestId, value) { bridge.__results && bridge.__results(requestId, value); }, _Reject(requestId, reason) { bridge.__results && bridge.__"
    "results(requestId, undefined, reason); }, _bindingsReady() { bridge._ContentLoaded = true; bridge._BindingsReady = true; bridge._nativeTrigger('Ready', []); }, "
    "BindingsReady() { if (this._OnReady) this._OnReady(); bridge.TriggerEvent = (name, ...args) => { if (typeof name === 'string' && (name.endsWith('.subscribe') ||"
    " name.endsWith('.subscribeMapEntry'))) { if (bridge._sub(name, args)) return true; window.webkit.messageHandlers.cs2.postMessage({type: 'event', name, args}); r"
    "eturn true; } window.webkit.messageHandlers.cs2.postMessage({type:'event',name:String(name),args}); return true; };   },  createJSModel(name, model) { window[na"
    "me] = model; },  updateWholeModel() {}, synchronizeModels() {},  enableImmediateLayout() {}, isImmediateLayoutEnabled() { return true; },  executeImmediateLayou"
    "tSync() {}, mock() {},  translate(value) {    if (value == null) return '';    try {      const xhr = new XMLHttpRequest();      xhr.open('GET', 'cs2loc://t?k='"
    " + encodeURIComponent(String(value)), false);      xhr.send();      if (xhr.responseText && xhr.responseText !== String(value)) return xhr.responseText;    } ca"
    "tch (e) {}    const fallback={'Menu.CONTINUE_GAME':'Continue Game','Menu.NEW_GAME':'New Game','Menu.LOAD_GAME':'Load Game','Menu.EDITOR':'Editor','Menu.PDX_MODS"
    "':'Paradox Mods','Menu.OPTIONS':'Options','Menu.CREDITS':'Credits','Menu.QUIT':'Quit','Common.BACK':'Back','Common.CONFIRM':'Confirm','Common.CANCEL':'Cancel','"
    "Common.PLAY':'Play'};    return fallback[String(value)] || String(value).replace(/^Common\\./,'').replace(/[_\\[\\]]/g,' ');  },};window.engine = bridge;try { c"
    "onst x = new XMLHttpRequest(); x.open('GET', 'cs2bind://r/', false); x.send(); const r = JSON.parse(x.responseText); if (r.n > 0) { bridge._ContentLoaded = true"
    "; bridge._BindingsReady = true; } for (const [n, a] of r.u) bridge._nativeTrigger(n, a); } catch (e) { window.webkit.messageHandlers.cs2.postMessage({type: 'err"
    "or', message: 'ready sync failed: ' + e}); }window.addEventListener('error', e => window.webkit.messageHandlers.cs2.postMessage({  type: 'error', message: e.mes"
    "sage, source: e.filename, line: e.lineno, column: e.colno,  stack: e.error && e.error.stack || null }));window.addEventListener('unhandledrejection', e => windo"
    "w.webkit.messageHandlers.cs2.postMessage({  type: 'rejection', message: String(e.reason), stack: e.reason && e.reason.stack || null }));})();";

static NSString *const kFontBootstrap =
    @"(() => {"
     "const css=`@font-face{font-family:'Overpass';src:url('assetdb://gameui/Fonts/Overpass-Regular.ttf') format('truetype');font-weight:400;font-style:normal;font-display:swap;}"
     "@font-face{font-family:'Overpass';src:url('assetdb://gameui/Fonts/Overpass-Bold.ttf') format('truetype');font-weight:700;font-style:normal;font-display:swap;}`;"
     "const style=document.createElement('style');style.textContent=css;document.documentElement.appendChild(style);"
     "})();";

// cohtml resolves var() inside a custom property where it is used; WebKit
// (per CSS spec) resolves it where it is declared, so :root aliases such as
// --iconWidth: var(--iconSize) freeze at the root value. Rewrite each use of
// such an alias into var(--alias, <its root definition>) and drop the root
// declaration, which reproduces cohtml's late resolution.
// cohtml layout defaults the game UI relies on. Options screen tab list (General / Graphics / Gameplay / ...): in cohtml every element is a flex item, so the tab buttons
// stack one per line; WebKit lays buttons out inline, side by side. Class names are the game UI's CSS-module names
// (options-screen.module.scss: menu, item). A global cohtml-defaults sheet was tried and broke the HUD bottom bar (lay-arm1).
// Diagnostic (CS2_UI_LAYOUTDIAG=1): every 3 s log elements that run past the bottom of the window, scroll containers,
// and text inputs' box metrics (js->native "diag" messages).
static NSString *const kLayoutDiag =
    @"setInterval(() => { try { const H = innerHeight, out = [];"
     " const d = e => (e.tagName.toLowerCase() + '.' + String(e.className || '').split(' ').filter(Boolean).slice(0, 3).join('.')).slice(0, 80);"
     " for (const e of document.querySelectorAll('body *')) { const r = e.getBoundingClientRect(); if (!r.width || !r.height) continue; const cs = getComputedStyle(e);"
     "  if (/(auto|scroll)/.test(cs.overflowY)) out.push({k: 'scroller', e: d(e), top: r.top | 0, h: r.height | 0, sh: e.scrollHeight, ch: e.clientHeight, st: e.scrollTop});"
     "  else if (r.bottom > H + 4 && e.parentElement && e.parentElement.getBoundingClientRect().bottom <= H + 4) out.push({k: 'overflows', e: d(e), top: r.top | 0, bottom: r.bottom | 0, ov: cs.overflowY, p: d(e.parentElement), pov: getComputedStyle(e.parentElement).overflowY, ph: e.parentElement.getBoundingClientRect().height | 0});"
     "  if (e.tagName === 'INPUT' && cs.display !== 'none') out.push({k: 'input', e: d(e), h: r.height | 0, pt: cs.paddingTop, pb: cs.paddingBottom, lh: cs.lineHeight, fs: cs.fontSize, bs: cs.boxSizing, va: cs.verticalAlign}); }"
     " for (const w of ['INPUT']) { const leaf = document.querySelector('input.input_MMV'); if (!leaf) continue;"
     "  for (let e = leaf, n = 0; e && n < 7; e = e.parentElement, n++) { const r = e.getBoundingClientRect(), cs = getComputedStyle(e); out.push({k: 'chain-' + w + n, e: d(e), w: r.width | 0, h: r.height | 0, disp: cs.display, fd: cs.flexDirection, ai: cs.alignItems, st: cs.height, mh: cs.minHeight, mb: cs.marginBottom, pb: cs.paddingBottom, kids: e.children.length}); } }"
     " window.webkit.messageHandlers.cs2.postMessage({type: 'diag', H, items: out.slice(0, 40)}); } catch (e) { window.webkit.messageHandlers.cs2.postMessage({type: 'diag', err: String(e)}); } }, 3000);";

static NSString *const kCohtmlLayoutDefaults =
    @"(() => { const css = '.menu_hb1 .item_pq7 { display: block; width: 100%; box-sizing: border-box; }'"
     // Dropdown choices (all dropdown themes share dropdown-menu_Swd): one per line. :where() = zero specificity, so a
     // theme that sets its own display (flag items) still wins.
     " + ':where(.dropdown-menu_Swd button) { display: block; width: 100%; box-sizing: border-box; }'"
     // cohtml flex items don't shrink by default and may get smaller than their content in height; WebKit's defaults
     // (shrink 1, min-height auto) made scroll containers grow to full content height (Options list 3928 px, no scrolling).
     // min-width stays auto: the HUD clock uses flex-basis 0% and collapses with min-width 0 (dd-arm3).
     " + ':where(*) { min-height: 0; flex-shrink: 0; }'"
     // Tool options panel (mouse-tool-options.module.scss): label and button row have flex-basis 0%; Yoga sizes the
     // shrink-to-fit panel by content, WebKit by basis, so the panel was 157 px and every row wrapped. One line per row.
     " + '.item_bZY > .label_RZX { flex: 0 0 auto; white-space: nowrap; } .item_bZY > .content_ZIz { flex: 1 0 auto; flex-wrap: nowrap; }'"
     // text fields: stretch to the row height so the text is centred (cohtml stretches, the input sat at its own height at the top)
     " + ' input.input_MMV { align-self: stretch; height: auto; box-sizing: border-box; }'"
     // dropdown toggles in form fields fill the field (cohtml stretched block-level buttons, WebKit shrink-wraps them)
     " + ' .field_iTK > button.dropdown-toggle_V9z { width: 100%; box-sizing: border-box; }';"
     "const st = document.createElement('style'); st.id = 'cs2-cohtml-layout'; st.textContent = css;"
     "(document.head || document.documentElement).prepend(st);"
     // Scroll containers must be allowed to shrink to the space they are given (the rule above stops all items shrinking, so
     // a scroll area grew to its content height and never scrolled: Map Options 871 px in a 700 px panel).
     " const fix = () => { for (const e of document.querySelectorAll('body *')) { if (!e.__cs2s) { const o = getComputedStyle(e).overflowY; if (o === 'auto' || o === 'scroll') { e.style.flexShrink = '1'; e.style.minHeight = '0'; e.__cs2s = 1; } }"
     "   if (e.__cs2s) { const p = e.parentElement; if (p && getComputedStyle(p).overflowY === 'hidden' && p.clientHeight > 0) { const m = p.clientHeight + 'px'; if (e.style.maxHeight !== m) e.style.maxHeight = m; } } } };"
     " let ft = 0; const sched = () => { if (!ft) ft = setTimeout(() => { ft = 0; try { fix(); } catch (e) {} }, 250); };"
     " new MutationObserver(sched).observe(document.documentElement, {childList: true, subtree: true}); setInterval(() => { try { fix(); } catch (e) {} }, 1500);"
     "})();";

// cohtml accepts a unitless 0 for a length custom property inside calc() (e.g. slider fill
// `left: calc(-1*var(--trackMargin))` with `--trackMargin:0`); WebKit drops such a declaration, so the slider fill had
// width 0. Rewrite length-type custom properties declared as bare 0 to 0px. Multipliers (used as calc(N*var())) stay.
static NSString *const kCssZeroUnitCompat =
    @"(() => { const keep = new Set(['--level','--nesting','--offset','--fontScaleChange']);"
     "const fix = () => { let n = 0, sheets = 0; for (const sh of document.styleSheets) { let rules; try { rules = sh.cssRules; } catch (e) { continue; } sheets++;"
     " const walk = rs => { for (const r of rs) { if (r.cssRules) walk(r.cssRules); if (!r.style) continue;"
     "  for (const p of [...r.style]) { if (p.startsWith('--') && !keep.has(p) && r.style.getPropertyValue(p).trim() === '0') { r.style.setProperty(p, '0px', r.style.getPropertyPriority(p)); n++; } } } };"
     " walk(rules); } return n; };"
     "const tryFix = (k) => { const n = fix(); if (!n && k < 50) { setTimeout(() => tryFix(k + 1), 200); return; }"
     " window.webkit.messageHandlers.cs2.postMessage({type: 'css-zero-compat', rewritten: n}); };"
     "tryFix(0); })();";

// Game Face sizes boxes border-box; WebKit's default content-box made the pause frame (.pause-overlay, a 4px white border
// at 100% size) 8px larger than the window, so only its top and left sides were on screen (2026-12-13).
static NSString *const kCssBoxCompat =
    @"(() => { const s = document.createElement('style'); s.id = 'cs2-box-compat';"
     "s.textContent = '[class*=\"pause-overlay_\"]{box-sizing:border-box !important;}';"
     "(document.head || document.documentElement).appendChild(s); })();";

static NSString *const kCssVarCompat =
    @"(() => { const fix = () => { const sheets = [...document.styleSheets]; const alias = new Map();"
     "for (const sh of sheets) { let rules; try { rules = sh.cssRules; } catch (e) { continue; }"
     " for (const r of rules) { if (r.selectorText !== ':root' || !r.style) continue;"
     "  for (const p of [...r.style]) { if (p.startsWith('--')) { const v = r.style.getPropertyValue(p).trim(); if (v.includes('var(')) { alias.set(p, v); r.style.removeProperty(p); } } } } }"
     "if (!alias.size) return 0; let n = 0; const re = /var\\(\\s*(--[\\w-]+)\\s*\\)/g;"
     "const walk = rules => { for (const r of rules) { if (r.cssRules) walk(r.cssRules); if (!r.style) continue;"
     " for (const p of [...r.style]) { const v = r.style.getPropertyValue(p); if (!v.includes('var(')) continue;"
     "  const nv = v.replace(re, (m, name) => alias.has(name) ? 'var(' + name + ', ' + alias.get(name) + ')' : m);"
     "  if (nv !== v) { r.style.setProperty(p, nv, r.style.getPropertyPriority(p)); n++; } } } };"
     "for (const sh of sheets) { try { walk(sh.cssRules); } catch (e) {} }"
     "window.webkit.messageHandlers.cs2.postMessage({type: 'css-compat', aliases: alias.size, rewritten: n}); return alias.size; };"
     "const tryFix = () => { if (!fix()) setTimeout(tryFix, 200); };"
     "if (document.readyState === 'complete') tryFix(); else window.addEventListener('load', tryFix); })();";

// Page-side input dispatcher. The game forwards mouse and keyboard to the view
// through cohtml's View.MouseEvent / View.KeyEvent (UIInputSystem); the shim
// turns those calls into window.__cs2in.* calls, which raise the DOM events a
// browser would. The WKWebView itself takes no OS input (CS2WebView below).
static NSString *const kInputDispatch =
    @"(() => { if (window.__cs2in) return; let last = null, dn = null, lastOv = null;"
     // cohtml tells the game the mouse is over the UI whenever the event target is not <body> (GameUISystem.OnNodeMouseEvent ->
     // InputManager.mouseOverUI); report the same to the host. A transparent element covering the whole viewport counts as the world.
     "const ov = t => { let o = !!t && t !== document.body && t !== document.documentElement;"
     " if (o) { const r = t.getBoundingClientRect(); if (r.width >= innerWidth * 0.98 && r.height >= innerHeight * 0.98) o = false; }"
     " if (o !== lastOv) { lastOv = o; window.webkit.messageHandlers.cs2.postMessage({type: 'over', v: o, tag: t ? t.tagName + '.' + String(t.className || '').slice(0, 60) : ''}); } };"
     "const el = (u, v) => document.elementFromPoint(u * innerWidth, v * innerHeight) || document.body;"
     "const mk = (t, type, u, v, o) => { const x = u * innerWidth, y = v * innerHeight; const C = type.startsWith('pointer') ? PointerEvent : MouseEvent;"
     " t.dispatchEvent(new C(type, Object.assign({bubbles: true, cancelable: true, view: window, clientX: x, clientY: y, screenX: x, screenY: y, pointerId: 1, pointerType: 'mouse', isPrimary: true, button: 0, buttons: 0}, o || {}))); };"
     // over/out bubble; enter/leave do not and fire on every ancestor whose hover state changes (the game's tooltips close on
     // native 'mouseleave', so without these they never hid)
     "const chain = t => { const a = []; for (let e = t; e; e = e.parentElement) a.push(e); return a; };"
     "const leave = (els, keep, u, v, o) => { for (const e of els) if (!keep.has(e)) { mk(e, 'pointerleave', u, v, Object.assign({bubbles: false, cancelable: false}, o)); mk(e, 'mouseleave', u, v, Object.assign({bubbles: false, cancelable: false}, o)); } };"
     "const hov = (t, u, v, b) => { if (t === last) return; const oc = last ? chain(last) : [], nc = chain(t);"
     " if (last) { mk(last, 'pointerout', u, v, {relatedTarget: t, buttons: b}); mk(last, 'mouseout', u, v, {relatedTarget: t, buttons: b}); leave(oc, new Set(nc), u, v, {relatedTarget: t, buttons: b}); }"
     " mk(t, 'pointerover', u, v, {relatedTarget: last, buttons: b}); mk(t, 'mouseover', u, v, {relatedTarget: last, buttons: b});"
     " const os = new Set(oc); for (const e of nc.reverse()) if (!os.has(e)) { mk(e, 'pointerenter', u, v, {bubbles: false, cancelable: false, relatedTarget: last, buttons: b}); mk(e, 'mouseenter', u, v, {bubbles: false, cancelable: false, relatedTarget: last, buttons: b}); }"
     " last = t; };"
     "const focusable = t => t && (t.tagName === 'INPUT' || t.tagName === 'TEXTAREA' || t.isContentEditable);"
     "const setVal = (t, v) => { const proto = t.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype; Object.getOwnPropertyDescriptor(proto, 'value').set.call(t, v); t.dispatchEvent(new InputEvent('input', {bubbles: true})); };"
     "const keyName = c => ({8: 'Backspace', 9: 'Tab', 13: 'Enter', 27: 'Escape', 32: ' ', 33: 'PageUp', 34: 'PageDown', 35: 'End', 36: 'Home', 37: 'ArrowLeft', 38: 'ArrowUp', 39: 'ArrowRight', 40: 'ArrowDown', 46: 'Delete', 16: 'Shift', 17: 'Control', 18: 'Alt'})[c] || (c >= 112 && c <= 123 ? 'F' + (c - 111) : String.fromCharCode(c).toLowerCase());"
     "window.__cs2in = {"
     " m(u, v, b) { const t = el(u, v); ov(t); hov(t, u, v, b); mk(t, 'pointermove', u, v, {buttons: b}); mk(t, 'mousemove', u, v, {buttons: b}); },"
     " d(u, v, btn, b) { const t = el(u, v); ov(t); hov(t, u, v, b); dn = t; mk(t, 'pointerdown', u, v, {button: btn, buttons: b}); mk(t, 'mousedown', u, v, {button: btn, buttons: b});"
     "  if (btn === 0) { if (focusable(t)) t.focus(); else if (focusable(document.activeElement)) document.activeElement.blur(); } },"
     " u(u, v, btn, b) { const t = el(u, v); mk(t, 'pointerup', u, v, {button: btn, buttons: b}); mk(t, 'mouseup', u, v, {button: btn, buttons: b});"
     "  if (btn === 0 && dn && (dn === t || dn.contains(t) || t.contains(dn))) mk(t, 'click', u, v, {button: 0, buttons: b}); if (btn === 2) mk(t, 'contextmenu', u, v, {button: 2, buttons: b}); dn = null; },"
     " w(u, v, dx, dy) { const t = el(u, v); ov(t); if (!t) return; const ok = t.dispatchEvent(new WheelEvent('wheel', {bubbles: true, cancelable: true, view: window, clientX: u * innerWidth, clientY: v * innerHeight, deltaX: dx, deltaY: dy, deltaMode: 0}));"
     // synthetic wheel events never scroll in WebKit (cohtml scrolls natively): scroll the nearest scrollable ancestor
     "  if (!ok) return; for (let e = t; e && e !== document.documentElement; e = e.parentElement) { const cs = getComputedStyle(e);"
     "   const sy = dy && /(auto|scroll)/.test(cs.overflowY) && e.scrollHeight > e.clientHeight, sx = dx && /(auto|scroll)/.test(cs.overflowX) && e.scrollWidth > e.clientWidth;"
     "   if (sy || sx) { e.scrollBy(sx ? dx : 0, sy ? dy : 0); break; } } },"
     " l() { if (lastOv !== false) { lastOv = false; window.webkit.messageHandlers.cs2.postMessage({type: 'over', v: false, tag: 'leave'}); } if (last) { mk(last, 'pointerout', 0, 0, {}); mk(last, 'mouseout', 0, 0, {}); leave(chain(last), new Set(), 0, 0, {}); last = null; } },"
     " k(type, code, sh, ct, al, me, rep) { const t = document.activeElement || document.body; const o = {bubbles: true, cancelable: true, keyCode: code, which: code, key: keyName(code), shiftKey: !!sh, ctrlKey: !!ct, altKey: !!al, metaKey: !!me, repeat: !!rep};"
     "  const ok = t.dispatchEvent(new KeyboardEvent(type, o)); if (type !== 'keydown' || !ok || !focusable(t) || t.isContentEditable) return;"
     "  const s = t.selectionStart ?? t.value.length, e = t.selectionEnd ?? s;"
     "  if (code === 8 && (s > 0 || e > s)) { const a = e > s ? s : s - 1; setVal(t, t.value.slice(0, a) + t.value.slice(e)); t.setSelectionRange(a, a); }"
     "  else if (code === 46 && e <= t.value.length) { setVal(t, t.value.slice(0, s) + t.value.slice(e > s ? e : s + 1)); t.setSelectionRange(s, s); }"
     "  else if (code === 37 || code === 39) { const p = Math.max(0, Math.min(t.value.length, s + (code === 37 ? -1 : 1))); t.setSelectionRange(p, p); } },"
     " c(code) { const t = document.activeElement; if (code < 32 || code === 127) return; const ch = String.fromCodePoint(code);"
     "  if (t) t.dispatchEvent(new KeyboardEvent('keypress', {bubbles: true, cancelable: true, key: ch, charCode: code, keyCode: code, which: code}));"
     "  if (!focusable(t) || t.isContentEditable) return; const s = t.selectionStart ?? t.value.length, e = t.selectionEnd ?? s;"
     "  setVal(t, t.value.slice(0, s) + ch + t.value.slice(e)); t.setSelectionRange(s + ch.length, s + ch.length); } }; })();";

// The page is composited over Unity's view but must not take OS input: the
// game reads mouse/keyboard itself and forwards UI input (kInputDispatch).
@interface CS2WebView : WKWebView
@end
@implementation CS2WebView
- (NSView *)hitTest:(NSPoint)point { return nil; }
- (BOOL)acceptsFirstResponder { return NO; }
@end

static NSString *ContentTypeForPath(NSString *path) {
    NSString *extension = path.pathExtension.lowercaseString;
    NSDictionary<NSString *, NSString *> *types = @{
        @"html" : @"text/html; charset=utf-8",
        @"css" : @"text/css; charset=utf-8",
        @"js" : @"application/javascript; charset=utf-8",
        @"mjs" : @"application/javascript; charset=utf-8",
        @"json" : @"application/json; charset=utf-8",
        @"uiHost" : @"application/json; charset=utf-8",
        @"svg" : @"image/svg+xml",
        @"png" : @"image/png",
        @"jpg" : @"image/jpeg",
        @"jpeg" : @"image/jpeg",
        @"gif" : @"image/gif",
        @"woff" : @"font/woff",
        @"woff2" : @"font/woff2",
        @"ttf" : @"font/ttf",
    };
    return types[extension] ?: @"application/octet-stream";
}

static BOOL IsSafeRelativePath(NSString *relative) {
    if (relative.length == 0 || [relative hasPrefix:@"/"] || [relative containsString:@"\\"]) {
        return NO;
    }
    for (NSString *component in [relative pathComponents]) {
        if ([component isEqualToString:@".."] || [component isEqualToString:@"."] ||
            component.length == 0) {
            return NO;
        }
    }
    return YES;
}

#pragma mark - assetdb:// scheme

static void ForgetGameTask(id<WKURLSchemeTask> task);

@interface CS2AssetSchemeHandler : NSObject <WKURLSchemeHandler>
@property(nonatomic, copy) NSString *root;
@end

extern "C" const char *cs2_cohtml_translate(const char *key);

@interface CS2LocSchemeHandler : NSObject <WKURLSchemeHandler>
@end

@implementation CS2LocSchemeHandler

- (void)webView:(WKWebView *)webView startURLSchemeTask:(id<WKURLSchemeTask>)task {
    NSURL *url = task.request.URL;
    NSString *key = nil;
    for (NSString *pair in [url.query componentsSeparatedByString:@"&"]) {
        NSArray<NSString *> *kv = [pair componentsSeparatedByString:@"="];
        if (kv.count == 2 && [kv[0] isEqualToString:@"k"]) {
            key = [kv[1] stringByRemovingPercentEncoding];
            break;
        }
    }
    if (key == nil && url.path.length > 1) {
        key = [url.path substringFromIndex:1];
    }
    const char *translated = cs2_cohtml_translate(key.UTF8String ?: "");
    NSData *data = [[NSString stringWithUTF8String:translated]
        dataUsingEncoding:NSUTF8StringEncoding];
    NSHTTPURLResponse *response =
        [[NSHTTPURLResponse alloc] initWithURL:url
                                    statusCode:200
                                   HTTPVersion:@"HTTP/1.1"
                                  headerFields:@{
                                      @"Content-Type" : @"text/plain; charset=utf-8",
                                      @"Access-Control-Allow-Origin" : @"*",
                                  }];
    [task didReceiveResponse:response];
    [task didReceiveData:data ? data : [NSData data]];
    [task didFinish];
}

- (void)webView:(WKWebView *)webView stopURLSchemeTask:(id<WKURLSchemeTask>)task {
    ForgetGameTask(task);
}

@end

// Game assets (assetdb://game/..., thumbnail://..., etc.) live in the game's AssetDatabase, not on disk: requests are queued
// here and answered from C# (Cs2Mac.UIAssets polls cs2ui_next_request each frame and calls cs2ui_respond with PNG bytes),
// the way the game's own GameUIResourceHandler answers CoHTML.
static NSMutableDictionary<NSNumber *, id<WKURLSchemeTask>> *gGameTasks;
static NSMutableArray<NSNumber *> *gGameQueue;
static NSMutableDictionary<NSNumber *, NSURL *> *gGameUrls;
static int gGameNext = 1;
static void QueueGameAsset(id<WKURLSchemeTask> task) {
    if (!gGameTasks) { gGameTasks = [NSMutableDictionary new]; gGameQueue = [NSMutableArray new]; gGameUrls = [NSMutableDictionary new]; }
    NSNumber *k = @(gGameNext++);
    gGameTasks[k] = task; gGameUrls[k] = task.request.URL; [gGameQueue addObject:k];
}
static void ForgetGameTask(id<WKURLSchemeTask> task) {
    for (NSNumber *k in [gGameTasks allKeysForObject:task]) { [gGameTasks removeObjectForKey:k]; [gGameUrls removeObjectForKey:k]; [gGameQueue removeObject:k]; }
}
extern "C" __attribute__((visibility("default"))) int cs2ui_next_request(char *buf, int cap) {
    __block int rid = 0;
    void (^b)(void) = ^{
        if (gGameQueue.count == 0) return;
        NSNumber *k = gGameQueue.firstObject; [gGameQueue removeObjectAtIndex:0];
        const char *u = gGameUrls[k].absoluteString.UTF8String;
        if (!u || (int)strlen(u) >= cap) { return; }
        strcpy(buf, u); rid = k.intValue;
    };
    if ([NSThread isMainThread]) b(); else dispatch_sync(dispatch_get_main_queue(), b);
    return rid;
}
extern "C" __attribute__((visibility("default"))) void cs2ui_respond(int rid, const uint8_t *data, int len, const char *mime) {
    NSData *d = data && len > 0 ? [NSData dataWithBytes:data length:len] : nil;
    NSString *m = [NSString stringWithUTF8String:mime ? mime : "application/octet-stream"];
    void (^b)(void) = ^{
        NSNumber *k = @(rid); id<WKURLSchemeTask> task = gGameTasks[k]; NSURL *url = gGameUrls[k];
        [gGameTasks removeObjectForKey:k]; [gGameUrls removeObjectForKey:k];
        if (!task) return;
        @try {
            if (!d) { [task didFailWithError:[NSError errorWithDomain:@"CS2NativeUI" code:404 userInfo:@{NSLocalizedDescriptionKey : @"game asset not found"}]]; return; }
            NSHTTPURLResponse *r = [[NSHTTPURLResponse alloc] initWithURL:url statusCode:200 HTTPVersion:@"HTTP/1.1"
                headerFields:@{@"Content-Type" : m, @"Content-Length" : [NSString stringWithFormat:@"%lu", (unsigned long)d.length], @"Access-Control-Allow-Origin" : @"*"}];
            [task didReceiveResponse:r]; [task didReceiveData:d]; [task didFinish];
        } @catch (NSException *e) { fprintf(stderr, "[cs2-ui] game asset respond: %s\n", e.reason.UTF8String); }
    };
    if ([NSThread isMainThread]) b(); else dispatch_async(dispatch_get_main_queue(), b);
}

@implementation CS2AssetSchemeHandler

- (void)webView:(WKWebView *)webView startURLSchemeTask:(id<WKURLSchemeTask>)task {
    NSURL *url = task.request.URL;
    fprintf(stderr, "[cs2-ui] asset request: %s\n", url.absoluteString.UTF8String);
    fflush(stderr);
    // thumbnail://ThumbnailCamera/... (asset menu icons) are answered from the game's ThumbnailCache in C# like assetdb://game
    if (url != nil && ((![url.host.lowercaseString isEqualToString:@"gameui"] && [url.scheme.lowercaseString isEqualToString:@"assetdb"])
                       || [url.scheme.lowercaseString isEqualToString:@"thumbnail"])) {
        QueueGameAsset(task);
        return;
    }
    if (url == nil || ![url.host.lowercaseString isEqualToString:@"gameui"]) {
        [task didFailWithError:[NSError errorWithDomain:@"CS2NativeUI"
                                                  code:404
                                              userInfo:@{
                                                  NSLocalizedDescriptionKey : @"unknown asset host"
                                              }]];
        return;
    }

    NSString *relative = url.path.stringByRemovingPercentEncoding;
    if (relative.length > 0 && [relative hasPrefix:@"/"]) {
        relative = [relative substringFromIndex:1];
    }
    if (relative.length == 0) {
        relative = @"index.html";
    }
    if (![relative isEqualToString:@"index.html"] && !IsSafeRelativePath(relative)) {
        [task didFailWithError:[NSError errorWithDomain:@"CS2NativeUI"
                                                  code:403
                                              userInfo:@{
                                                  NSLocalizedDescriptionKey : @"unsafe asset path"
                                              }]];
        return;
    }

    NSString *canonicalRoot = self.root.stringByStandardizingPath;
    NSString *path = [[canonicalRoot stringByAppendingPathComponent:relative]
        stringByStandardizingPath];
    if (![path hasPrefix:[canonicalRoot stringByAppendingString:@"/"]]) {
        [task didFailWithError:[NSError errorWithDomain:@"CS2NativeUI"
                                                  code:403
                                              userInfo:@{
                                                  NSLocalizedDescriptionKey :
                                                      @"asset escaped root"
                                              }]];
        return;
    }

    NSData *data = [NSData dataWithContentsOfFile:path options:0 error:nil];
    if (data == nil) {
        fprintf(stderr, "[cs2-ui] asset missing: %s\n", path.UTF8String);
        fflush(stderr);
        [task didFailWithError:[NSError
                                   errorWithDomain:@"CS2NativeUI"
                                              code:404
                                          userInfo:@{
                                              NSLocalizedDescriptionKey :
                                                  [NSString stringWithFormat:@"not found: %@",
                                                                             relative]
                                          }]];
        return;
    }

    NSString *contentType = ContentTypeForPath(path);
    // WKURLSchemeHandler ignores NSURLResponse.MIMEType for many content
    // types; an NSHTTPURLResponse with an explicit Content-Type header is
    // honoured and is required for text/html to be parsed as a document.
    NSHTTPURLResponse *response =
        [[NSHTTPURLResponse alloc] initWithURL:url
                                   statusCode:200
                                  HTTPVersion:@"HTTP/1.1"
                                 headerFields:@{
                                     @"Content-Type" : contentType,
                                     @"Content-Length" :
                                         [NSString stringWithFormat:@"%lu",
                                                                    (unsigned long)data.length],
                                     @"Access-Control-Allow-Origin" : @"*",
                                 }];
    [task didReceiveResponse:response];
    [task didReceiveData:data];
    [task didFinish];
    fprintf(stderr, "[cs2-ui] asset served: %s type=%s bytes=%lu\n", relative.UTF8String,
            contentType.UTF8String, (unsigned long)data.length);
    fflush(stderr);
}

- (void)webView:(WKWebView *)webView stopURLSchemeTask:(id<WKURLSchemeTask>)task {
    ForgetGameTask(task);
}

@end

#pragma mark - cs2bind:// synchronous calls

extern "C" char *cs2_cohtml_dispatch_sync(const char *name, const char *args_json);
extern "C" char *cs2_cohtml_ready_sync(void);

@interface CS2BindSchemeHandler : NSObject <WKURLSchemeHandler>
@end

@implementation CS2BindSchemeHandler

- (void)webView:(WKWebView *)webView startURLSchemeTask:(id<WKURLSchemeTask>)task {
    NSURL *url = task.request.URL;
    NSString *event = nil, *args = nil;
    for (NSString *pair in [url.query componentsSeparatedByString:@"&"]) {
        NSRange eq = [pair rangeOfString:@"="];
        if (eq.location == NSNotFound) continue;
        NSString *k = [pair substringToIndex:eq.location];
        NSString *v = [[pair substringFromIndex:eq.location + 1] stringByRemovingPercentEncoding];
        if ([k isEqualToString:@"e"]) event = v;
        else if ([k isEqualToString:@"a"]) args = v;
    }
    char *result = [url.host isEqualToString:@"r"] ? cs2_cohtml_ready_sync()
                                                    : cs2_cohtml_dispatch_sync(event.UTF8String, args.UTF8String ?: "[]");
    NSData *data = [NSData dataWithBytes:result length:strlen(result)];
    free(result);
    NSHTTPURLResponse *response =
        [[NSHTTPURLResponse alloc] initWithURL:url
                                    statusCode:200
                                   HTTPVersion:@"HTTP/1.1"
                                  headerFields:@{
                                      @"Content-Type" : @"application/json; charset=utf-8",
                                      @"Access-Control-Allow-Origin" : @"*",
                                  }];
    [task didReceiveResponse:response];
    [task didReceiveData:data];
    [task didFinish];
}

- (void)webView:(WKWebView *)webView stopURLSchemeTask:(id<WKURLSchemeTask>)task {
    ForgetGameTask(task);
}

@end

#pragma mark - script messages

@interface CS2MessageHandler : NSObject <WKScriptMessageHandler>
@end

extern "C" void cs2hud_set_over(int v);

@implementation CS2MessageHandler

- (void)userContentController:(WKUserContentController *)userContentController
      didReceiveScriptMessage:(WKScriptMessage *)message {
    NSDictionary *dict = [message.body isKindOfClass:[NSDictionary class]] ? message.body : nil;
    NSString *type = dict[@"type"];

    if ([type isEqualToString:@"event"] && [dict[@"name"] isKindOfClass:[NSString class]]) {
        NSString *name = dict[@"name"];
        NSArray *args = [dict[@"args"] isKindOfClass:[NSArray class]] ? dict[@"args"] : @[];
        NSData *json = [NSJSONSerialization dataWithJSONObject:args options:0 error:nil];
        NSString *jsonText =
            json ? [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding] : @"[]";
        cs2_cohtml_dispatch_event(name.UTF8String, jsonText.UTF8String);
        return;
    }

    if ([type isEqualToString:@"over"]) {
        int v = [dict[@"v"] boolValue] ? 1 : 0;
        cs2hud_set_over(v);
        static int logged = 0;
        if (logged < 40) { logged++; fprintf(stderr, "[cs2-ui] mouse over UI=%d (%s)\n", v, [[dict[@"tag"] description] UTF8String] ?: ""); }
        return;
    }

    if ([type isEqualToString:@"call"] && [dict[@"name"] isKindOfClass:[NSString class]]) {
        NSArray *args = [dict[@"args"] isKindOfClass:[NSArray class]] ? dict[@"args"] : @[];
        NSData *json = [NSJSONSerialization dataWithJSONObject:args options:0 error:nil];
        NSString *jsonText = json ? [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding] : @"[]";
        int rid = [dict[@"requestId"] respondsToSelector:@selector(intValue)] ? [dict[@"requestId"] intValue] : 0;
        cs2_cohtml_call([dict[@"name"] UTF8String], jsonText.UTF8String, rid);
        return;
    }
    NSData *raw = [NSJSONSerialization dataWithJSONObject:dict ?: @{@"raw" : message.body}
                                                 options:0
                                                   error:nil];
    fprintf(stderr, "[cs2-ui] js->native: %s\n",
            raw ? [[[NSString alloc] initWithData:raw encoding:NSUTF8StringEncoding] UTF8String]
                : "(unencodable)");
}

@end

#pragma mark - host

@interface CS2WebKitHost : NSObject <WKNavigationDelegate>
@property(nonatomic, strong) WKWebView *webView;
@property(nonatomic, strong) CS2AssetSchemeHandler *schemeHandler;
@property(nonatomic, strong) CS2MessageHandler *messageHandler;
@property(nonatomic, assign) UiRuntime *runtime;
@property(nonatomic, copy) NSString *root;
@property(nonatomic, strong) NSWindow *fallbackWindow;
@property(nonatomic, assign) BOOL pageReadyDelivered;
@end

@implementation CS2WebKitHost

- (NSWindow *)targetWindow {
    NSWindow *window = NSApp.keyWindow ?: NSApp.mainWindow;
    if (window != nil && window.contentView != nil) {
        return window;
    }
    for (NSWindow *candidate in NSApp.windows) {
        if (candidate.isVisible && candidate.contentView != nil) {
            return candidate;
        }
    }
    return nil;
}

- (NSWindow *)ensureWindow {
    NSWindow *window = [self targetWindow];
    if (window != nil) {
        return window;
    }

    // No Unity window visible yet: keep the UI alive in its own window so the
    // binding graph still initialises, and re-parent later if needed.
    NSRect frame = NSMakeRect(0, 0, 1760, 990);
    NSWindow *fallback = [[NSWindow alloc]
        initWithContentRect:frame
                  styleMask:(NSWindowStyleMaskTitled | NSWindowStyleMaskClosable |
                             NSWindowStyleMaskResizable)
                    backing:NSBackingStoreBuffered
                      defer:NO];
    fallback.title = @"Cities: Skylines II";
    fallback.backgroundColor = NSColor.blackColor;
    [fallback center];
    [fallback makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];
    self.fallbackWindow = fallback;
    fprintf(stderr, "[cs2-ui] no host window found; using fallback window\n");
    return fallback;
}

- (NSString *)resolveRoot:(NSString *)root {
    NSFileManager *fm = NSFileManager.defaultManager;
    NSMutableArray<NSString *> *candidates = [NSMutableArray array];
    if (root.length > 0) {
        [candidates addObject:root];
    }
    NSString *bundle = [[NSBundle mainBundle] bundlePath];
    if (bundle.length > 0) {
        [candidates addObject:[bundle
                                  stringByAppendingPathComponent:
                                      @"Contents/Resources/Data/StreamingAssets/Content/Game/UI"]];
        [candidates addObject:[bundle stringByAppendingPathComponent:
                                           @"Contents/Resources/Data/Content/Game/UI"]];
        [candidates addObject:[bundle
                                  stringByAppendingPathComponent:@"Contents/Resources/Data/"
                                                                 @"StreamingAssets/Game/UI"]];
    }
    for (NSString *candidate in candidates) {
        NSString *index = [candidate stringByAppendingPathComponent:@"index.html"];
        if ([fm fileExistsAtPath:index]) {
            fprintf(stderr, "[cs2-ui] UI root: %s\n", candidate.UTF8String);
            return candidate.stringByStandardizingPath;
        }
    }
    fprintf(stderr, "[cs2-ui] no UI root with index.html found; tried %lu candidates\n",
            (unsigned long)candidates.count);
    return nil;
}

- (BOOL)startWithRoot:(NSString *)root {
    NSString *resolved = [self resolveRoot:root];
    if (resolved == nil) {
        return NO;
    }
    self.root = resolved;

    NSWindow *window = [self ensureWindow];
    if (window == nil) {
        fprintf(stderr, "[cs2-ui] no window available for the UI host\n");
        return NO;
    }

    CGFloat width = MAX(window.contentView.bounds.size.width, 640.0);
    CGFloat height = MAX(window.contentView.bounds.size.height, 480.0);
    self.runtime = cs2_ui_create((uint32_t)width, (uint32_t)height);

    WKWebViewConfiguration *configuration = [[WKWebViewConfiguration alloc] init];
    self.schemeHandler = [CS2AssetSchemeHandler new];
    self.schemeHandler.root = self.root;
    [configuration setURLSchemeHandler:self.schemeHandler forURLScheme:@(kSchemeName)];
    [configuration setURLSchemeHandler:self.schemeHandler forURLScheme:@"thumbnail"];
    [configuration setURLSchemeHandler:[CS2LocSchemeHandler new] forURLScheme:@"cs2loc"];
    [configuration setURLSchemeHandler:[CS2BindSchemeHandler new] forURLScheme:@"cs2bind"];
    self.messageHandler = [CS2MessageHandler new];
    [configuration.userContentController addScriptMessageHandler:self.messageHandler name:@"cs2"];

    WKUserScript *script = [[WKUserScript alloc] initWithSource:kEngineBridge
                                                   injectionTime:WKUserScriptInjectionTimeAtDocumentStart
                                                forMainFrameOnly:YES];
    [configuration.userContentController addUserScript:script];
    WKUserScript *fontScript = [[WKUserScript alloc] initWithSource:kFontBootstrap
                                                       injectionTime:WKUserScriptInjectionTimeAtDocumentStart
                                                    forMainFrameOnly:YES];
    [configuration.userContentController addUserScript:fontScript];
    [configuration.userContentController addUserScript:[[WKUserScript alloc]
        initWithSource:kInputDispatch
         injectionTime:WKUserScriptInjectionTimeAtDocumentStart
      forMainFrameOnly:YES]];
    if (getenv("CS2_UI_LAYOUTDIAG"))
        [configuration.userContentController addUserScript:[[WKUserScript alloc]
            initWithSource:kLayoutDiag injectionTime:WKUserScriptInjectionTimeAtDocumentEnd forMainFrameOnly:YES]];
    if (!getenv("CS2_NO_LAYOUT_COMPAT"))
        [configuration.userContentController addUserScript:[[WKUserScript alloc]
            initWithSource:kCohtmlLayoutDefaults
             injectionTime:WKUserScriptInjectionTimeAtDocumentStart
          forMainFrameOnly:YES]];
    if (!getenv("CS2_NO_LAYOUT_COMPAT"))
        [configuration.userContentController addUserScript:[[WKUserScript alloc]
            initWithSource:kCssZeroUnitCompat
             injectionTime:WKUserScriptInjectionTimeAtDocumentEnd
          forMainFrameOnly:YES]];
    [configuration.userContentController addUserScript:[[WKUserScript alloc]
        initWithSource:kCssBoxCompat
         injectionTime:WKUserScriptInjectionTimeAtDocumentEnd
      forMainFrameOnly:YES]];
    [configuration.userContentController addUserScript:[[WKUserScript alloc]
        initWithSource:kCssVarCompat
         injectionTime:WKUserScriptInjectionTimeAtDocumentEnd
      forMainFrameOnly:YES]];

    self.webView = [[CS2WebView alloc] initWithFrame:window.contentView.bounds
                                      configuration:configuration];
    self.webView.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
    self.webView.navigationDelegate = self;
    // Diagnostics only: CS2_UI_EVAL_FILE=<path> -> each time the file changes, run it in the page and log the result.
    if (const char *evalPath = getenv("CS2_UI_EVAL_FILE")) {
        NSString *path = [NSString stringWithUTF8String:evalPath];
        __block NSDate *last = nil;
        WKWebView *wv = self.webView;
        [NSTimer scheduledTimerWithTimeInterval:1.0 repeats:YES block:^(NSTimer *t) {
            NSDate *m = [[NSFileManager defaultManager] attributesOfItemAtPath:path error:nil].fileModificationDate;
            if (m == nil || (last != nil && [m isEqualToDate:last])) return;
            last = m;
            NSString *src = [NSString stringWithContentsOfFile:path encoding:NSUTF8StringEncoding error:nil];
            if (src.length == 0) return;
            [wv evaluateJavaScript:src completionHandler:^(id r, NSError *e) {
                NSString *out = e ? [@"ERROR " stringByAppendingString:e.localizedDescription] : [NSString stringWithFormat:@"%@", r];
                fprintf(stderr, "[cs2-ui] eval-result: %s\n", out.UTF8String);
                [out writeToFile:[path stringByAppendingString:@".out"] atomically:YES encoding:NSUTF8StringEncoding error:nil];
            }];
        }];
    }
    // Keep this opaque while the Unity renderer is still being ported. It
    // prevents a transparent WebKit surface from appearing as a black frame
    // when Metal/ECS rendering has not produced a background yet.
    [self.webView setValue:@NO forKey:@"drawsBackground"];
    self.webView.layer.backgroundColor = NSColor.clearColor.CGColor;
    self.webView.allowsBackForwardNavigationGestures = NO;

    [window.contentView addSubview:self.webView positioned:NSWindowAbove relativeTo:nil];
    if (getenv("CS2_HIDE_UI")) { self.webView.hidden = YES; fprintf(stderr, "[cs2-ui] ORCH diagnostic: WebView hidden\n"); }
    [self.webView loadRequest:[NSURLRequest
                                 requestWithURL:[NSURL URLWithString:@"assetdb://gameui/index.html"]]];

    fprintf(stderr, "[cs2-ui] host started: %.0fx%.0f\n", width, height);
    return YES;
}

- (void)webView:(WKWebView *)webView
    didFinishNavigation:(WKNavigation *)navigation {
    fprintf(stderr, "[cs2-ui] page finished loading\n");
    if (self.pageReadyDelivered) {
        return;
    }
    self.pageReadyDelivered = YES;
    // Defer director delivery out of the WebKit navigation delegate. Calling
    // managed SWIG director callbacks (mono_runtime_invoke) re-entrantly from
    // inside didFinishNavigation can make the engine wait on itself on the
    // main thread. One run-loop turn later the delegate stack has unwound.
    dispatch_async(dispatch_get_main_queue(), ^{
        fprintf(stderr, "[cs2-ui] delivering page-ready (deferred)\n");
        fflush(stderr);
        cs2_cohtml_on_page_ready();
    });
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(1500 * NSEC_PER_MSEC)),
                   dispatch_get_main_queue(), ^{
        [self eval:"(() => { const b=document.body; const r=b&&b.querySelector('.app-container_Y5l'); const e=window.engine; window.webkit.messageHandlers.cs2.postMessage({type:'dom-state', ready:document.readyState, bodyClass:b&&b.className||'', children:b&&b.childElementCount||0, text:(b&&b.innerText||'').slice(0,500), root:!!r, engine:!!e, initialized:!!(e&&e._Initialized), bindingsReady:!!(e&&e._BindingsReady), contentLoaded:!!(e&&e._ContentLoaded), markup:(b&&b.innerHTML||'').slice(0,1200)}); })();"];
    });
    // Diagnostic: the shipped React bundle does not subscribe to menu.maps on
    // the default menu screen, so MenuUISystem's maps binding is never emitted
    // and NewGame's map lookup NREs. Inject the same subscribe call the game
    // makes when the New Game screen is opened. Gated; no effect by default.
    if (getenv("CS2_SUBSCRIBE_MAPS")) {
        for (int k = 0; k < 2; k++) {
            dispatch_after(dispatch_time(DISPATCH_TIME_NOW,
                (int64_t)((k == 0 ? 30.0 : 100.0) * NSEC_PER_MSEC)),
                dispatch_get_main_queue(), ^{
                [self eval:"window.engine && window.engine.TriggerEvent && "
                           "window.engine.TriggerEvent('menu.maps.subscribe');"];
                fprintf(stderr, "[cs2-ui] injected menu.maps.subscribe\n"); fflush(stderr);
            });
        }
    }
    // Optional real-gameplay trigger: dispatch the same `menu.newGame` event
    // the shipped React bundle sends when the user clicks "New Game", driving
    // GameManager.Load(Game, NewGame, map) with real assets. Gated so normal
    // runs are unaffected.
    fprintf(stderr, "[cs2-ui] AUTO-CHECK getenv=%s\n",
            getenv("CS2_AUTONEWGAME") ? getenv("CS2_AUTONEWGAME") : "(null)");
    fflush(stderr);
    if (getenv("CS2_AUTONEWGAME")) {
        fprintf(stderr, "[cs2-ui] AUTO NEW GAME scheduled\n"); fflush(stderr);
        dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(20.0 * NSEC_PER_SEC)),
                       dispatch_get_main_queue(), ^{
            const char *map = getenv("CS2_AUTONEWGAME_MAP");
            if (!map || !*map) map = "bf8036b291428535b986c757fda3e627";
            char json[512];
            snprintf(json, sizeof(json),
                     "[{\"mapId\":\"%s\",\"cityName\":\"PortTest\",\"theme\":\"\","
                     "\"options\":{},\"gameMode\":\"Default\"},false]", map);
            fprintf(stderr, "[cs2-ui] AUTO NEW GAME -> menu.newGame %s\n", json);
            fflush(stderr);
            cs2_cohtml_dispatch_event("menu.newGame", json);
        });
    }
}

- (void)webView:(WKWebView *)webView
    didFailNavigation:(WKNavigation *)navigation
            withError:(NSError *)error {
    fprintf(stderr, "[cs2-ui] navigation failed: %s\n", error.localizedDescription.UTF8String);
}

- (void)webView:(WKWebView *)webView
    didFailProvisionalNavigation:(WKNavigation *)navigation
                       withError:(NSError *)error {
    fprintf(stderr, "[cs2-ui] provisional load failed: %s\n",
            error.localizedDescription.UTF8String);
}

- (BOOL)eval:(const char *)javascript {
    if (self.webView == nil || javascript == nullptr) {
        return NO;
    }
    NSString *script = [NSString stringWithUTF8String:javascript];
    [self.webView evaluateJavaScript:script completionHandler:nil];
    return YES;
}

- (void)stop {
    [self.webView removeFromSuperview];
    self.webView = nil;
    if (self.runtime != nullptr) {
        cs2_ui_destroy(self.runtime);
        self.runtime = nullptr;
    }
}

@end

static CS2WebKitHost *gHost;

// ORCH diagnostic: hide the WebKit layer after a real load so the Unity HDRP 3D
// render can be verified directly (no HTML backdrop covering it).
extern "C" void cs2_hide_webview(void) {
    dispatch_async(dispatch_get_main_queue(), ^{
        if (gHost != nil && gHost.webView != nil) {
            gHost.webView.hidden = YES;
            fprintf(stderr, "[cs2-ui] ORCH: WebView hidden after load\n");
        }
    });
}

bool cs2_webkit_host_start(const char *ui_root) {
    NSString *root = ui_root ? [NSString stringWithUTF8String:ui_root] : nil;
    BOOL isMain = [NSThread isMainThread];
    fprintf(stderr, "[cs2-ui] host_start called isMain=%d\n", isMain ? 1 : 0);
    fflush(stderr);
    void (^block)(void) = ^{
        if (gHost != nil) {
            return;
        }
        gHost = [CS2WebKitHost new];
        if (![gHost startWithRoot:root]) {
            gHost = nil;
        }
    };
    if (isMain) {
        block();
    } else {
        // Never block a Unity worker on the main queue: if Unity's main thread
        // is waiting on that worker, dispatch_sync is an ABBA deadlock. The
        // only caller (cohtml_shim's CreateView) treats this as fire-and-forget.
        dispatch_async(dispatch_get_main_queue(), block);
    }
    return YES;  // host creation is idempotent; caller uses this only for logging
}

void cs2_webkit_host_stop(void) {
    void (^block)(void) = ^{
        [gHost stop];
        gHost = nil;
    };
    if ([NSThread isMainThread]) {
        block();
    } else {
        dispatch_async(dispatch_get_main_queue(), block);
    }
}

bool cs2_webkit_host_resize(uint32_t width, uint32_t height) {
    if (gHost == nil || gHost.runtime == nullptr) {
        return false;
    }
    return cs2_ui_resize(gHost.runtime, width, height);
}

bool cs2_webkit_host_emit_event(const char *name, const char *payload_json) {
    if (gHost == nil || name == nullptr) {
        return false;
    }
    __block BOOL result = NO;
    void (^block)(void) = ^{
        if (gHost.runtime == nullptr) {
            return;
        }
        cs2_ui_enqueue_event(gHost.runtime, name, payload_json ? payload_json : "");
        NSString *eventName = [NSString stringWithUTF8String:name];
        NSString *args = payload_json ? [NSString stringWithUTF8String:payload_json] : @"[]";
        if (args.length == 0) {
            args = @"[]";
        }
        NSData *encoded = [NSJSONSerialization dataWithJSONObject:@[ eventName ]
                                                         options:0
                                                           error:nil];
        NSString *array = encoded
            ? [[NSString alloc] initWithData:encoded encoding:NSUTF8StringEncoding]
            : @"[\"\"]";
        NSString *quoted = [array substringWithRange:NSMakeRange(1, array.length - 2)];
        NSString *script = [NSString stringWithFormat:
                                         @"window.engine&&window.engine._nativeTrigger(%@,%@);",
                                         quoted, args];
        result = [gHost eval:script.UTF8String];
    };
    // dispatch_sync(main_queue) from a Mono worker trapped in
    // _os_semaphore_dispose when the worker was torn down while blocked.
    // Callers ignore the result, so fire-and-forget is correct here.
    if ([NSThread isMainThread]) {
        block();
    } else {
        dispatch_async(dispatch_get_main_queue(), block);
    }
    return true;
}

bool cs2_webkit_host_eval(const char *javascript) {
    CS2WebKitHost *host = gHost;   // strong local: gHost is main-queue owned
    if (host == nil || javascript == nullptr) {
        return false;
    }
    std::string scriptCopy(javascript);   // caller's pointer may be transient
    void (^block)(void) = ^{ [host eval:scriptCopy.c_str()]; };
    if ([NSThread isMainThread]) {
        block();
    } else {
        dispatch_async(dispatch_get_main_queue(), block);
    }
    return true;   // result is intentionally fire-and-forget
}

#ifdef CS2_HOST_STANDALONE
static NSWindow *gStandaloneWindow;

int main(int argc, const char **argv) {
    @autoreleasepool {
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        [NSApp finishLaunching];

        NSRect frame = NSMakeRect(0, 0, 1760, 990);
        gStandaloneWindow = [[NSWindow alloc]
            initWithContentRect:frame
                      styleMask:(NSWindowStyleMaskTitled | NSWindowStyleMaskClosable |
                                 NSWindowStyleMaskResizable)
                        backing:NSBackingStoreBuffered
                          defer:NO];
        gStandaloneWindow.title = @"Cities: Skylines II native UI probe";
        gStandaloneWindow.backgroundColor = NSColor.blackColor;
        [gStandaloneWindow center];
        [gStandaloneWindow makeKeyAndOrderFront:nil];
        [NSApp activateIgnoringOtherApps:YES];

        const char *root = argc > 1 ? argv[1] : nullptr;
        if (!cs2_webkit_host_start(root)) {
            fprintf(stderr, "[cs2-ui] host start failed\n");
            return 1;
        }
        [NSApp run];
    }
    return 0;
}
#endif
