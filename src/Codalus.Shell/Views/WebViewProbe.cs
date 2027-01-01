using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Codalus.Shell.Docking;

namespace Codalus.Shell.Views;

/// <summary>
/// An experiment, not a feature: a web view in a document tab of the natively compiled shell. It answers what a plugin's
/// web view document would need: whether the system's web view starts under Native AOT, whether the page and the shell can
/// message each other, and what draws on top when an in-window dialog opens over it.
/// </summary>
public sealed class WebViewProbeDocument : ShellDocument
{
    public const string DocumentId = "webViewProbe";

    public WebViewProbeDocument()
    {
        Id = DocumentId;
        Title = "Web view test";
    }

    public override string Kind => "webViewProbe";

    /// <summary>One view for the tab's life, so that leaving the tab and coming back can keep the page.</summary>
    public WebViewProbeView View => field ??= new WebViewProbeView();
}

/// <summary>The page, with what it and the shell told each other written to standard output as <c>[webview-probe]</c> lines.</summary>
public sealed class WebViewProbeView : Panel
{
    private const string Page = """
        <!doctype html><html><head><meta charset="utf-8"><style>
        body{margin:0;font:15px sans-serif;background:#ffe9a8;color:#222;padding:24px}
        #grid{display:grid;grid-template-columns:repeat(6,1fr);gap:10px;margin-top:16px}
        #grid div{background:#d9480f;color:#fff;padding:28px 8px;text-align:center;border-radius:6px}
        input,button{font:inherit;padding:6px}
        </style></head><body>
        <h2>This is a web page inside a document tab</h2>
        <p>Engine: <span id="ua"></span></p>
        <p><input id="t" placeholder="type here" size="40"> <button id="b">Send to the IDE</button> IDE says: <b id="r">nothing yet</b></p>
        <div id="grid"></div>
        <script>
        const send = m => window.invokeCSharpAction(JSON.stringify(m));
        document.getElementById('ua').textContent = navigator.userAgent;
        for (let i = 1; i <= 24; i++) { const d = document.createElement('div'); d.textContent = 'Web ' + i; document.getElementById('grid').append(d); }
        window.fromIde = text => { document.getElementById('r').textContent = text; };
        document.getElementById('b').onclick = () => send({ kind: 'button', text: document.getElementById('t').value });
        document.addEventListener('keydown', e => send({ kind: 'key', text: (e.ctrlKey ? 'Ctrl+' : '') + (e.shiftKey ? 'Shift+' : '') + e.key }));
        </script></body></html>
        """;

    private readonly NativeWebView _web = new() { Background = Brushes.White };

    /// <summary>What the page looked like when something in-window opened over it; under the web view, which covers it.</summary>
    private readonly Image _picture = new() { Stretch = Stretch.Fill };

    private ShellHost? _shell;
    private bool _covering;

    public WebViewProbeView()
    {
        Children.Add(_picture);
        _web.AdapterCreated += (_, _) => Log($"adapter created: {_web.AdapterInfo}");
        _web.AdapterDestroyed += (_, _) => Log("adapter destroyed");
        _web.NavigationCompleted += (_, e) => Log($"navigation completed: {e.IsSuccess}");
        _web.WebMessageReceived += (_, e) => _ = Dispatcher.UIThread.InvokeAsync(() => OnMessageAsync(e.Body));
        Children.Add(_web);
        Current = this;
        _web.NavigateToString(Page);
    }

    /// <summary>On Linux, puts the page's picture in its place while a dialog or the palette is open in the window.</summary>
    public void StandInFor(ShellHost shell)
    {
        if (!OperatingSystem.IsLinux() || _shell is not null)
        {
            return;
        }

        _shell = shell;
        shell.Dialogs.PropertyChanged += OnOverlayChanged;
        shell.Palette.PropertyChanged += OnOverlayChanged;
    }

    private bool IsCovered => _shell is { } shell && (shell.Dialogs.IsOpen || shell.Palette.IsOpen);

    private void OnOverlayChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == "IsOpen")
        {
            _ = Dispatcher.UIThread.InvokeAsync(CoverAsync);
        }
    }

    private async Task CoverAsync()
    {
        if (!IsCovered)
        {
            _web.IsVisible = true;
            return;
        }

        if (_covering || !_web.IsVisible)
        {
            return;
        }

        _covering = true;
        try
        {
            var started = Stopwatch.GetTimestamp();
            if (await WebViewSnapshot.TakeAsync(_web).ConfigureAwait(true) is { } picture)
            {
                (_picture.Source as IDisposable)?.Dispose();
                _picture.Source = picture;
                Log($"picture of the page: {picture.PixelSize} for {Bounds.Size}, {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms");
            }
            else
            {
                Log("no picture of the page");
            }

            if (TopLevel.GetTopLevel(this) is { } window)
            {
                // Without these, one black frame shows between the web view going and the picture being drawn.
                WebViewSnapshot.KeepPixelsWhenUncovered(window);
                await NextFrameAsync(window).ConfigureAwait(true);
                await NextFrameAsync(window).ConfigureAwait(true);
            }

            _web.IsVisible = !IsCovered; // it may have closed meanwhile
        }
        finally
        {
            _covering = false;
        }
    }

    private static Task NextFrameAsync(TopLevel window)
    {
        var drawn = new TaskCompletionSource();
        window.RequestAnimationFrame(_ => drawn.SetResult());
        return drawn.Task;
    }

    [SuppressMessage("Design", "CA1031", Justification = "Each system's web view throws its own; the experiment reports it.")]
    private async Task OnMessageAsync(string? body)
    {
        Log($"message from the page: {body}");
        try
        {
            using var message = JsonDocument.Parse(body ?? "{}");
            if (message.RootElement.TryGetProperty("kind", out var kind) && kind.GetString() == "button")
            {
                var text = JsonEncodedText.Encode("got " + message.RootElement.GetProperty("text").GetString());
                var result = await _web.InvokeScript($"window.fromIde(\"{text}\"); document.getElementById('r').textContent").ConfigureAwait(true);
                Log($"script result: {result}");
            }
        }
        catch (Exception error)
        {
            Log($"failed: {error}");
        }
    }

    /// <summary>
    /// <c>CODALUS_WEBVIEW_PROBE=1</c>: the test without a person, for a CI runner. Each <c>SHOT name</c> line holds its state
    /// for five seconds, for a screenshot taken from outside (the window drawn by the app itself wouldn't show a native view).
    /// </summary>
    [SuppressMessage("Design", "CA1031", Justification = "The experiment reports whatever fails.")]
    public static async Task RunAsync(ShellHost shell)
    {
        try
        {
            var document = new WebViewProbeDocument();
            await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(true); // after the file of --open, which takes the front
            shell.Layout.OpenDocument(document);
            document.View.StandInFor(shell);
            await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(true);
            await ShotAsync("1-page").ConfigureAwait(true);
            if (Current is { } view)
            {
                await view._web.InvokeScript("document.getElementById('t').value = 'hello'; document.getElementById('b').click(); 'clicked'").ConfigureAwait(true);
            }

            await ShotAsync("2-message").ConfigureAwait(true);
            var dialog = shell.Dialogs.ConfirmAsync("Dialog over a web view", "Is this dialog in front of the page?", "Yes");
            await ShotAsync("3-dialog").ConfigureAwait(true);
            if (!OperatingSystem.IsLinux()) // there the picture stands in
            {
                Current?._web.IsVisible = false;
                await ShotAsync("4-dialog-page-hidden").ConfigureAwait(true);
                Current?._web.IsVisible = true;
            }

            Log($"dialog already closed by a key: {dialog.IsCompleted}");
            shell.Dialogs.Cancel();
            await dialog.ConfigureAwait(true);
            await ShotAsync("5-dialog-closed").ConfigureAwait(true);
            if (OperatingSystem.IsLinux())
            {
                shell.ShowCommandPalette();
                await ShotAsync("5b-palette").ConfigureAwait(true);
                await ShotAsync("5c-palette-closed").ConfigureAwait(true);
                Log($"text after both: {await document.View._web.InvokeScript("document.getElementById('t').value").ConfigureAwait(true)}");
            }

            shell.OpenSettings();
            await ShotAsync("6-other-tab").ConfigureAwait(true);
            shell.Layout.OpenDocument(document);
            await ShotAsync("7-back-to-the-page").ConfigureAwait(true);

            // The same again, asking the web view to live on while its tab isn't shown.
            await document.View._web.InvokeScript("document.getElementById('t').value = 'kept'").ConfigureAwait(true);
            var kept = document.View._web.BeginReparenting(true);
            shell.OpenSettings();
            await ShotAsync("8-other-tab-kept").ConfigureAwait(true);
            shell.Layout.OpenDocument(document);
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
            kept.Dispose();
            await ShotAsync("9-back-to-the-kept-page").ConfigureAwait(true);
            Log($"kept text: {await document.View._web.InvokeScript("document.getElementById('t').value").ConfigureAwait(true)}");
        }
        catch (Exception error)
        {
            Log($"failed: {error}");
        }

        Log("DONE");
    }

    private static WebViewProbeView? Current { get; set; }

    private static async Task ShotAsync(string name)
    {
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        Log($"SHOT {name}");
        await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
    }

    private static void Log(string text) => Console.WriteLine($"[webview-probe] {text}");
}
