using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Codalus.Shell.Views;

/// <summary>
/// An experiment (WebViewProbe.cs): a picture of what a WebKitGTK web view shows, to stand in for it while an in-window
/// dialog is open. WebKit draws it itself, so it doesn't matter what covers the page on the screen. Linux only.
/// </summary>
internal static unsafe partial class WebViewSnapshot
{
    private const string WebKit = "libwebkit2gtk-4.1.so.0";
    private const string GLib = "libglib-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string X11 = "libX11.so.6";
    private const string Cairo = "libcairo.so.2";

    /// <summary>The visible part of the page, or null when this web view isn't WebKitGTK's or WebKit couldn't draw it.</summary>
    public static Task<Bitmap?> TakeAsync(NativeWebView web)
    {
        if (!OperatingSystem.IsLinux() || web.TryGetPlatformHandle() is not IGtkWebViewPlatformHandle { WebKitWebView: not 0 } handle)
        {
            return Task.FromResult<Bitmap?>(null);
        }

        // GTK is used only on its own thread: its main loop runs Start there, and later Finished.
        var request = new Request(handle.WebKitWebView);
        _ = g_object_ref(request.View);
        _ = g_idle_add(&Start, GCHandle.ToIntPtr(GCHandle.Alloc(request)));
        return request.Done.Task;
    }

    /// <summary>
    /// X11 fills what a closing or hidden child window uncovers with the parent's background (black) until the parent draws
    /// it. With no background the page's last pixels stay there instead.
    /// </summary>
    public static void KeepPixelsWhenUncovered(TopLevel window)
    {
        if (!OperatingSystem.IsLinux() || window.TryGetPlatformHandle() is not { HandleDescriptor: "XID", Handle: not 0 } handle || XOpenDisplay(0) is not (not 0 and var display))
        {
            return;
        }

        _ = XSetWindowBackgroundPixmap(display, handle.Handle, 0);
        nint* children;
        uint count;
        nint root, parent;
        if (XQueryTree(display, handle.Handle, &root, &parent, &children, &count) != 0 && children != null)
        {
            for (var i = 0; i < count; i++)
            {
                _ = XSetWindowBackgroundPixmap(display, children[i], 0);
            }

            _ = XFree((nint)children);
        }

        _ = XCloseDisplay(display);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Start(nint data)
    {
        var request = (Request)GCHandle.FromIntPtr(data).Target!;
        webkit_web_view_get_snapshot(request.View, region: 0 /* visible */, options: 0, cancellable: 0, &Finished, data);
        return 0; // once
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Finished(nint source, nint result, nint data)
    {
        var handle = GCHandle.FromIntPtr(data);
        var request = (Request)handle.Target!;
        handle.Free();
        nint error = 0;
        var surface = webkit_web_view_get_snapshot_finish(request.View, result, &error);
        Bitmap? picture = null;
        if (surface != 0)
        {
            cairo_surface_flush(surface);
            var pixels = cairo_image_surface_get_data(surface);
            var size = new PixelSize(cairo_image_surface_get_width(surface), cairo_image_surface_get_height(surface));
            if (pixels != 0 && size is { Width: > 0, Height: > 0 })
            {
                // Cairo's ARGB32 is BGRA in memory on a little-endian machine, premultiplied; the bitmap copies it.
                picture = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, pixels, size, new Vector(96, 96), cairo_image_surface_get_stride(surface));
            }

            cairo_surface_destroy(surface);
        }

        if (error != 0)
        {
            g_error_free(error);
        }

        g_object_unref(request.View);
        request.Done.SetResult(picture);
    }

    private sealed record Request(nint View)
    {
        public TaskCompletionSource<Bitmap?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [LibraryImport(X11)]
    private static partial nint XOpenDisplay(nint name);

    [LibraryImport(X11)]
    private static partial int XCloseDisplay(nint display);

    [LibraryImport(X11)]
    private static partial int XFree(nint data);

    [LibraryImport(X11)]
    private static partial int XSetWindowBackgroundPixmap(nint display, nint window, nint pixmap);

    [LibraryImport(X11)]
    private static partial int XQueryTree(nint display, nint window, nint* root, nint* parent, nint** children, uint* count);

    [LibraryImport(GLib)]
    private static partial uint g_idle_add(delegate* unmanaged[Cdecl]<nint, int> function, nint data);

    [LibraryImport(GLib)]
    private static partial void g_error_free(nint error);

    [LibraryImport(GObject)]
    private static partial nint g_object_ref(nint instance);

    [LibraryImport(GObject)]
    private static partial void g_object_unref(nint instance);

    [LibraryImport(WebKit)]
    private static partial void webkit_web_view_get_snapshot(nint view, int region, uint options, nint cancellable, delegate* unmanaged[Cdecl]<nint, nint, nint, void> callback, nint data);

    [LibraryImport(WebKit)]
    private static partial nint webkit_web_view_get_snapshot_finish(nint view, nint result, nint* error);

    [LibraryImport(Cairo)]
    private static partial void cairo_surface_flush(nint surface);

    [LibraryImport(Cairo)]
    private static partial void cairo_surface_destroy(nint surface);

    [LibraryImport(Cairo)]
    private static partial nint cairo_image_surface_get_data(nint surface);

    [LibraryImport(Cairo)]
    private static partial int cairo_image_surface_get_width(nint surface);

    [LibraryImport(Cairo)]
    private static partial int cairo_image_surface_get_height(nint surface);

    [LibraryImport(Cairo)]
    private static partial int cairo_image_surface_get_stride(nint surface);
}
