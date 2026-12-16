// Keys, clicks and pictures for a game window on an XWayland display of its own (game_linux.py).
//   xse find <name-substring>            -> "<id> <x> <y> <w> <h> <name>" per match
//   xse key <chord> [hold-ms]            -> e.g. ctrl+shift+t, Return, F4, w
//   xse type <text>                      -> types ASCII text
//   xse click <x> <y> [button]           -> absolute root coordinates
//   xse down|up <key or mouse1-3> [x y]   -> holds one until the other (setk do hold, release)
//   xse shot <id> <out.ppm>              -> XGetImage of the window
#include <X11/Xlib.h>
#include <X11/Xutil.h>
#include <X11/XKBlib.h>
#include <X11/extensions/XTest.h>
#include <X11/keysym.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <unistd.h>
#include <ctype.h>

static Display *d;

static char *window_name(Window w)
{
    Atom net = XInternAtom(d, "_NET_WM_NAME", False), utf8 = XInternAtom(d, "UTF8_STRING", False);
    Atom type; int format; unsigned long n, after; unsigned char *data = NULL;
    if (XGetWindowProperty(d, w, net, 0, 1024, False, utf8, &type, &format, &n, &after, &data) == Success && data)
        return (char *)data;
    char *name = NULL;
    if (XFetchName(d, w, &name) && name) return name;
    return NULL;
}

static void walk(Window w, const char *needle)
{
    char *name = window_name(w);
    if (name && strcasestr(name, needle)) {
        XWindowAttributes a; XGetWindowAttributes(d, w, &a);
        int x, y; Window child;
        XTranslateCoordinates(d, w, DefaultRootWindow(d), 0, 0, &x, &y, &child);
        if (a.map_state == IsViewable) printf("0x%lx %d %d %d %d %s\n", w, x, y, a.width, a.height, name);
    }
    if (name) XFree(name);
    Window root, parent, *kids; unsigned int n;
    if (XQueryTree(d, w, &root, &parent, &kids, &n)) {
        for (unsigned int i = 0; i < n; i++) walk(kids[i], needle);
        if (kids) XFree(kids);
    }
}

static KeySym sym(const char *s)
{
    if (!strcasecmp(s, "ctrl")) return XK_Control_L;
    if (!strcasecmp(s, "shift")) return XK_Shift_L;
    if (!strcasecmp(s, "alt")) return XK_Alt_L;
    if (!strcasecmp(s, "enter")) return XK_Return;
    if (!strcasecmp(s, "esc")) return XK_Escape;
    if (!strcasecmp(s, "backspace")) return XK_BackSpace;
    if (!strcasecmp(s, "pageup")) return XK_Page_Up;
    if (!strcasecmp(s, "pagedown")) return XK_Page_Down;
    KeySym k = XStringToKeysym(s);
    if (k != NoSymbol) return k;
    char name[64] = "";     // X has it as Page_Up or F4
    for (int i = 0; s[i] && i < 63; i++) name[i] = i && s[i - 1] != '_' ? tolower((unsigned char)s[i]) : toupper((unsigned char)s[i]);
    return XStringToKeysym(name);
}

static KeyCode code(KeySym k, const char *name)
{
    KeyCode c = k == NoSymbol ? 0 : XKeysymToKeycode(d, k);
    if (!c) { fprintf(stderr, "no such key: %s\n", name); exit(1); }
    return c;
}

static void press(KeyCode c, Bool down)
{
    XTestFakeKeyEvent(d, c, down, CurrentTime);
    XFlush(d);
}

static void chord(const char *spec, int hold)
{
    char buf[256]; strncpy(buf, spec, sizeof buf - 1); buf[sizeof buf - 1] = 0;
    KeyCode keys[8]; int n = 0;
    for (char *t = strtok(buf, "+"); t && n < 8; t = strtok(NULL, "+")) keys[n++] = code(sym(t), t);
    for (int i = 0; i < n; i++) { press(keys[i], True); usleep(30000); }
    usleep(hold * 1000);
    for (int i = n - 1; i >= 0; i--) { press(keys[i], False); usleep(30000); }
}

static void type_text(const char *s)
{
    for (; *s; s++) {
        KeySym k = (unsigned char)*s;     // X numbers them as ASCII does
        KeyCode c = code(k, s);
        Bool shift = XkbKeycodeToKeysym(d, c, 0, 0) != k;
        if (shift) press(code(XK_Shift_L, "shift"), True);
        press(c, True); usleep(15000); press(c, False); usleep(15000);
        if (shift) press(code(XK_Shift_L, "shift"), False);
    }
}

static int shot(Window w, const char *path)
{
    XWindowAttributes a;
    if (!XGetWindowAttributes(d, w, &a)) return 1;
    XImage *img = XGetImage(d, w, 0, 0, a.width, a.height, AllPlanes, ZPixmap);
    if (!img) { fprintf(stderr, "XGetImage failed\n"); return 1; }
    FILE *f = fopen(path, "wb");
    if (!f) return 1;
    fprintf(f, "P6\n%d %d\n255\n", a.width, a.height);
    unsigned char *row = (unsigned char *)malloc((size_t)a.width * 3);
    if (!row) { fclose(f); XDestroyImage(img); return 1; }
    for (int y = 0; y < a.height; y++) {
        for (int x = 0; x < a.width; x++) {
            unsigned long p = XGetPixel(img, x, y);
            row[x * 3]     = (unsigned char)((p & img->red_mask) >> 16);
            row[x * 3 + 1] = (unsigned char)((p & img->green_mask) >> 8);
            row[x * 3 + 2] = (unsigned char)(p & img->blue_mask);
        }
        fwrite(row, 1, (size_t)a.width * 3, f);
    }
    free(row);
    fclose(f);
    XDestroyImage(img);
    return 0;
}

int main(int argc, char **argv)
{
    if (argc < 2) { fprintf(stderr, "usage: see source\n"); return 2; }
    d = XOpenDisplay(NULL);
    if (!d) { fprintf(stderr, "cannot open display\n"); return 1; }
    const char *cmd = argv[1];
    if (!strcmp(cmd, "find") && argc > 2) walk(DefaultRootWindow(d), argv[2]);
    else if (!strcmp(cmd, "key") && argc > 2) chord(argv[2], argc > 3 ? atoi(argv[3]) : 60);
    else if (!strcmp(cmd, "type") && argc > 2) type_text(argv[2]);
    else if (!strcmp(cmd, "click") && argc > 3) {
        int b = argc > 4 ? atoi(argv[4]) : 1;
        XTestFakeMotionEvent(d, -1, atoi(argv[2]), atoi(argv[3]), CurrentTime); XFlush(d); usleep(80000);
        XTestFakeButtonEvent(d, b, True, CurrentTime); XFlush(d); usleep(80000);
        XTestFakeButtonEvent(d, b, False, CurrentTime); XFlush(d);
    }
    else if ((!strcmp(cmd, "down") || !strcmp(cmd, "up")) && argc > 2) {
        Bool down = !strcmp(cmd, "down");
        int b = !strncasecmp(argv[2], "mouse", 5) && argv[2][5] >= '1' && argv[2][5] <= '3' && !argv[2][6] ? argv[2][5] - '0' : 0;
        if (b) {
            if (down && argc > 4) { XTestFakeMotionEvent(d, -1, atoi(argv[3]), atoi(argv[4]), CurrentTime); XFlush(d); usleep(80000); }
            XTestFakeButtonEvent(d, b, down, CurrentTime); XFlush(d);
        }
        else press(code(sym(argv[2]), argv[2]), down);
        usleep(50000);     // a frame, so the game sees it
    }
    else if (!strcmp(cmd, "shot") && argc > 3) return shot(strtoul(argv[2], NULL, 0), argv[3]);
    else { fprintf(stderr, "bad command\n"); return 2; }
    XCloseDisplay(d);
    return 0;
}
