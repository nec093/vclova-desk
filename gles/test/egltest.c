/*
 * Standalone check of the software GLES driver: initialize EGL the way Android apps do (through
 * libEGL.so), list the configs, create a pbuffer and a GLES 2.0 context, compile shaders, draw and
 * read the pixels back.  Build: see gles/build_test.sh.  Run as root in the guest.
 */
#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static void check(const char *what)
{
    EGLint e = eglGetError();
    GLenum g = glGetError();
    if (e != EGL_SUCCESS || g != GL_NO_ERROR)
        printf("  [%s] egl error 0x%x gl error 0x%x\n", what, e, g);
}

static GLuint shader(GLenum type, const char *src)
{
    GLuint s = glCreateShader(type);
    glShaderSource(s, 1, &src, NULL);
    glCompileShader(s);
    GLint ok = 0;
    glGetShaderiv(s, GL_COMPILE_STATUS, &ok);
    if (!ok) {
        char log[512];
        glGetShaderInfoLog(s, sizeof log, NULL, log);
        printf("  shader compile failed: %s\n", log);
    }
    return s;
}

int main(int argc, char **argv)
{
    EGLDisplay dpy = eglGetDisplay(EGL_DEFAULT_DISPLAY);
    printf("display %p\n", dpy);
    EGLint major = 0, minor = 0;
    if (!eglInitialize(dpy, &major, &minor)) {
        printf("eglInitialize failed: 0x%x\n", eglGetError());
        return 1;
    }
    printf("EGL %d.%d  vendor=%s  version=%s\n", major, minor,
           eglQueryString(dpy, EGL_VENDOR), eglQueryString(dpy, EGL_VERSION));
    printf("EGL extensions: %s\n", eglQueryString(dpy, EGL_EXTENSIONS));

    EGLint n = 0;
    eglGetConfigs(dpy, NULL, 0, &n);
    printf("%d configs\n", n);
    EGLConfig *cfgs = calloc(n ? n : 1, sizeof *cfgs);
    eglGetConfigs(dpy, cfgs, n, &n);
    for (int i = 0; i < n && i < 40; i++) {
        EGLint id, st, rt, vis, r, g, b, a, d, s;
        eglGetConfigAttrib(dpy, cfgs[i], EGL_CONFIG_ID, &id);
        eglGetConfigAttrib(dpy, cfgs[i], EGL_SURFACE_TYPE, &st);
        eglGetConfigAttrib(dpy, cfgs[i], EGL_RENDERABLE_TYPE, &rt);
        eglGetConfigAttrib(dpy, cfgs[i], EGL_NATIVE_VISUAL_ID, &vis);
        eglGetConfigAttrib(dpy, cfgs[i], EGL_RED_SIZE, &r);
        eglGetConfigAttrib(dpy, cfgs[i], EGL_GREEN_SIZE, &g);
        eglGetConfigAttrib(dpy, cfgs[i], EGL_BLUE_SIZE, &b);
        eglGetConfigAttrib(dpy, cfgs[i], EGL_ALPHA_SIZE, &a);
        eglGetConfigAttrib(dpy, cfgs[i], EGL_DEPTH_SIZE, &d);
        eglGetConfigAttrib(dpy, cfgs[i], EGL_STENCIL_SIZE, &s);
        printf("  cfg %2d: surface=0x%x render=0x%x visual=%d rgba=%d%d%d%d depth=%d stencil=%d\n",
               id, st, rt, vis, r, g, b, a, d, s);
    }

    /* the same attributes Chromium 52 (WebView) asks for: ChooseConfig() in ui/gl/gl_surface_egl.cc */
    const EGLint want[] = { EGL_BUFFER_SIZE, 32, EGL_ALPHA_SIZE, 8, EGL_BLUE_SIZE, 8, EGL_GREEN_SIZE, 8, EGL_RED_SIZE, 8,
                            EGL_RENDERABLE_TYPE, EGL_OPENGL_ES2_BIT, EGL_SURFACE_TYPE, EGL_WINDOW_BIT | EGL_PBUFFER_BIT,
                            EGL_NONE };
    EGLConfig cfg;
    EGLint got = 0;
    if (!eglChooseConfig(dpy, want, &cfg, 1, &got) || got < 1) {
        printf("no ES2 pbuffer config (0x%x)\n", eglGetError());
        return 2;
    }
    const EGLint pb[] = { EGL_WIDTH, 64, EGL_HEIGHT, 64, EGL_NONE };
    EGLSurface surf = eglCreatePbufferSurface(dpy, cfg, pb);
    printf("pbuffer %p\n", surf);
    const EGLint ca[] = { EGL_CONTEXT_CLIENT_VERSION, 2, EGL_NONE };
    EGLContext ctx = eglCreateContext(dpy, cfg, EGL_NO_CONTEXT, ca);
    printf("context %p\n", ctx);
    if (!eglMakeCurrent(dpy, surf, surf, ctx)) {
        printf("eglMakeCurrent failed 0x%x\n", eglGetError());
        return 3;
    }
    printf("GL_VENDOR=%s\nGL_RENDERER=%s\nGL_VERSION=%s\nGLSL=%s\n", glGetString(GL_VENDOR),
           glGetString(GL_RENDERER), glGetString(GL_VERSION), glGetString(GL_SHADING_LANGUAGE_VERSION));
    printf("GL_EXTENSIONS=%s\n", glGetString(GL_EXTENSIONS));

    glViewport(0, 0, 64, 64);
    glClearColor(0.f, 0.f, 1.f, 1.f);
    glClear(GL_COLOR_BUFFER_BIT);
    GLuint vs = shader(GL_VERTEX_SHADER, "attribute vec2 p; void main(){ gl_Position = vec4(p, 0.0, 1.0); }");
    GLuint fs = shader(GL_FRAGMENT_SHADER, "precision mediump float; void main(){ gl_FragColor = vec4(1.0, 0.5, 0.0, 1.0); }");
    GLuint prog = glCreateProgram();
    glAttachShader(prog, vs);
    glAttachShader(prog, fs);
    glBindAttribLocation(prog, 0, "p");
    glLinkProgram(prog);
    GLint ok = 0;
    glGetProgramiv(prog, GL_LINK_STATUS, &ok);
    printf("program link: %s\n", ok ? "ok" : "FAILED");
    const GLfloat tri[] = { -1.f, -1.f, 3.f, -1.f, -1.f, 3.f };     /* covers the whole viewport */
    glUseProgram(prog);
    glEnableVertexAttribArray(0);
    glVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 0, tri);
    glDrawArrays(GL_TRIANGLES, 0, 3);
    unsigned char px[4] = { 0 };
    glReadPixels(32, 32, 1, 1, GL_RGBA, GL_UNSIGNED_BYTE, px);
    printf("pixel(32,32) after draw = %d %d %d %d  (expected 255 127/128 0 255)\n", px[0], px[1], px[2], px[3]);
    check("end");
    printf("eglSwapBuffers on the pbuffer: %s\n", eglSwapBuffers(dpy, surf) ? "ok" : "failed");

    /* surfaceless: what Chromium's offscreen contexts use when EGL_KHR_surfaceless_context exists */
    if (eglMakeCurrent(dpy, EGL_NO_SURFACE, EGL_NO_SURFACE, ctx))
        printf("surfaceless MakeCurrent: ok\n");
    else
        printf("surfaceless MakeCurrent: failed 0x%x\n", eglGetError());
    eglMakeCurrent(dpy, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    eglDestroySurface(dpy, surf);
    eglDestroyContext(dpy, ctx);
    eglTerminate(dpy);
    if (getenv("EGLTEST_MAPS")) {      /* which GL libraries did this process load, and from where? */
        FILE *f = fopen("/proc/self/maps", "r");
        char l[512];
        while (f && fgets(l, sizeof l, f))
            if (strstr(l, "glapi") || strstr(l, "mesa") || strstr(l, "swrast") || strstr(l, "GLES") || strstr(l, "libEGL"))
                fputs(l, stdout);
        if (f) fclose(f);
    }
    printf("done\n");
    return 0;
}
