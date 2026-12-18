using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using SaruPdf.Documents;

namespace SaruPdf.Views;

internal sealed class PdfView : UserControl
{
    private const string RuntimeDownload = "https://developer.microsoft.com/microsoft-edge/webview2/#download-section";
    private PdfDocument document;
    private int initialPage = 1;
    private readonly string? userDataFolder;
    private readonly WebView2 web = new() { Dock = DockStyle.Fill, AllowExternalDrop = false, DefaultBackgroundColor = Color.White };
    private readonly Label notice = new() { Dock = DockStyle.Fill, Text = "PDF Viewer を準備しています…", TextAlign = ContentAlignment.MiddleCenter, Padding = new Padding(24), AutoEllipsis = true };
    private readonly Button runtimeLink = new() { Dock = DockStyle.Bottom, Height = 44, Text = "Microsoft 公式サイトで WebView2 Runtime を入手", Visible = false };
    private readonly PageNumberInput pageInput = new();
    private readonly Label pageHint = new()
    {
        AutoSize = true, Visible = false, Padding = new Padding(12, 8, 12, 8),
        BackColor = Color.FromArgb(36, 48, 68), ForeColor = Color.White,
        AccessibleName = "移動先のページ番号", Anchor = AnchorStyles.Top | AnchorStyles.Right
    };
    private bool started;
    private bool ready;
    private string? findTerm;
    private PdfPageViewState? pendingView;
    private Task restoringView = Task.CompletedTask;
    private Task initializingHistory = Task.CompletedTask;
    private Task initializingExternalComments = Task.CompletedTask;
    private string? pageStatusSession;
    private ulong pageStatusNavigation;
    private ulong navigationId;
    public event Action<string>? OpenRequested;
    public event Action? OpenDialogRequested;
    public event Action? CloseRequested;
    public event Func<Keys, bool>? CommandKeyRequested;
    public event Action<int>? PageJumpRequested;
    internal event Action<int, int>? FindStatusChanged;

    public PdfView(PdfDocument document, string? userDataFolder = null)
    {
        this.document = document;
        this.userDataFolder = userDataFolder;
        Controls.Add(web);
        Controls.Add(notice);
        Controls.Add(runtimeLink);
        Controls.Add(pageHint);
        notice.BringToFront();
        Resize += (_, _) => PositionPageHint();
        runtimeLink.Click += (_, _) => OpenBrowser(new Uri(RuntimeDownload));
    }

    public async Task LoadAsync()
    {
        if (started || IsDisposed) return;
        started = true;
        try
        {
            string userData = userDataFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SaruPDF", "WebView2", $"Session-{Process.GetCurrentProcess().SessionId}");
            var environment = await CoreWebView2Environment.CreateAsync(null, userData);
            if (IsDisposed || Disposing) return;
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.AllowHostInputProcessing = true;
            await web.EnsureCoreWebView2Async(environment, options);
            if (IsDisposed || Disposing) return;
            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.HiddenPdfToolbarItems = Enum.GetValues<CoreWebView2PdfToolbarItems>()
                .Aggregate(CoreWebView2PdfToolbarItems.None, (all, item) => all | item);
            core.NavigationStarting += NavigationStarting;
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (e.IsUserInitiated) RouteLink(e.Uri);
            };
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
            core.NavigationCompleted += (_, e) =>
            {
                if (IsDisposed) return;
                ready = e.IsSuccess;
                if (e.IsSuccess)
                {
                    notice.Visible = false; runtimeLink.Visible = false;
                    navigationId = e.NavigationId;
                    var state = pendingView; pendingView = null;
                    restoringView = state is null ? Task.CompletedTask : RestorePageViewAsync(state, e.NavigationId);
                    initializingHistory = InitializeLocationHistoryAsync(e.NavigationId);
                    initializingExternalComments = InitializeExternalCommentsAsync(document.Path, e.NavigationId);
                }
                else ShowFailure($"PDF を表示できませんでした（{e.WebErrorStatus}）。\nファイルが破損していないか、アクセス可能か確認してください。", false);
            };
            core.ProcessFailed += (_, e) => ShowFailure($"PDF Viewer が停止しました（{e.ProcessFailedKind}）。\nこのウィンドウを閉じて、PDF を開き直してください。", false);
            try
            {
                core.Find.MatchCountChanged += (_, _) => ReportFindStatus();
                core.Find.ActiveMatchIndexChanged += (_, _) => ReportFindStatus();
            }
            catch (Exception ex) when (ex is InvalidCastException or NotImplementedException or COMException) { }
            web.KeyDown += (_, e) =>
            {
                if (CommandKeyRequested?.Invoke(e.KeyData) == true)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
                if (TryHandlePageKey(e.KeyData))
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    return;
                }
                if (e.Modifiers != Keys.Control || e.KeyCode is not (Keys.O or Keys.W)) return;
                e.Handled = true;
                e.SuppressKeyPress = true;
                bool open = e.KeyCode == Keys.O;
                // A synchronous dialog inside this callback would block WebView2.
                BeginInvoke(() =>
                {
                    if (IsDisposed) return;
                    if (open) OpenDialogRequested?.Invoke();
                    else CloseRequested?.Invoke();
                });
            };
            var uri = new UriBuilder(document.Uri) { Fragment = $"toolbar=0&page={initialPage}&view=FitH" }.Uri;
            core.Navigate(uri.AbsoluteUri);
        }
        catch (Exception ex) when (IsDisposed || Disposing) { _ = ex; }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowFailure("WebView2 Runtime が見つかりません。\n下の Microsoft 公式サイトから Evergreen Runtime（x64）をインストールし、\nSaruPDF のすべてのウィンドウを閉じてから再起動してください。", true);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or DllNotFoundException)
        {
            ShowFailure($"PDF Viewer を初期化できませんでした。\n{ex.Message}\nWebView2 Runtime とユーザーデータフォルダーのアクセス権を確認してください。", true);
        }
    }

    internal bool TryHandlePageKey(Keys keyData)
    {
        if (!ready || (keyData & Keys.Modifiers) != Keys.None) return false;
        var key = keyData & Keys.KeyCode;
        int digit = key is >= Keys.D0 and <= Keys.D9 ? key - Keys.D0
            : key is >= Keys.NumPad0 and <= Keys.NumPad9 ? key - Keys.NumPad0 : -1;
        if (digit >= 0)
        {
            bool appended = pageInput.Append(digit);
            UpdatePageHint(appended ? null : "ページ番号は10桁以内で入力してください。");
            return true;
        }
        if (!pageInput.IsActive) return false;
        if (key == Keys.Back)
        {
            pageInput.Backspace();
            UpdatePageHint();
            return true;
        }
        if (key == Keys.Escape)
        {
            CancelPageInput();
            return true;
        }
        if (key == Keys.Enter)
        {
            if (!pageInput.TryGetPage(out int page)) UpdatePageHint("1以上のページ番号を入力してください。");
            else
            {
                CancelPageInput();
                // Queue navigation outside WebView2's synchronous keyboard callback.
                BeginInvoke(() => GoToPage(page));
            }
            return true;
        }
        CancelPageInput();
        return false;
    }

    internal void CancelPageInput()
    {
        pageInput.Clear();
        pageHint.Visible = false;
    }

    private void ReportFindStatus()
    {
        if (web.CoreWebView2 is { } core && findTerm is not null)
            FindStatusChanged?.Invoke(core.Find.ActiveMatchIndex, core.Find.MatchCount);
    }
    internal async Task<bool> FindAsync(string term, bool previous)
    {
        if (!ready || web.CoreWebView2 is not { } core) return false;
        if (findTerm != term)
        {
            core.Find.Stop();
            var options = core.Environment.CreateFindOptions();
            options.FindTerm = term; options.ShouldHighlightAllMatches = true; options.SuppressDefaultFindDialog = true;
            findTerm = term;
            try { await core.Find.StartAsync(options); }
            catch { findTerm = null; throw; }
            if (previous && !IsDisposed) core.Find.FindPrevious();
        }
        else if (previous) core.Find.FindPrevious();
        else core.Find.FindNext();
        if (!IsDisposed) ReportFindStatus();
        return true;
    }
    internal void StopFind()
    {
        findTerm = null;
        try { if (web.CoreWebView2 is { } core) core.Find.Stop(); }
        catch (Exception ex) when (ex is InvalidCastException or NotImplementedException or COMException) { }
    }

    internal async Task ChangeViewAsync(PdfViewCommand command)
    {
        await restoringView;
        if (!ready || web.CoreWebView2 is null) return;
        string method = command switch
        {
            PdfViewCommand.FitWidth => "fitToWidth", PdfViewCommand.FitPage => "fitToPage",
            PdfViewCommand.ZoomIn => "zoomIn", _ => "zoomOut"
        };
        await PdfViewportBridge.EvaluateAsync(web.CoreWebView2, $$"""
            (() => { const v = window.viewer?.viewport_; if (!v?.documentDimensions_) return false; v.{{method}}(); return true; })()
            """);
    }

    private async Task InitializeLocationHistoryAsync(ulong navigation)
    {
        try
        {
            await restoringView;
            // Let the renderer apply the initial URL page/zoom before tracking.
            await Task.Delay(300);
            for (int attempt = 0; attempt < 25 && !IsDisposed && navigationId == navigation; attempt++)
            {
                var result = await PdfViewportBridge.EvaluateAsync(web.CoreWebView2, PdfLocationHistory.Install);
                if (result is { ValueKind: System.Text.Json.JsonValueKind.True }) return;
                await Task.Delay(100);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private async Task InitializeExternalCommentsAsync(string path, ulong navigation)
    {
        try
        {
            var labels = await Task.Run(() => PdfExternalCommentLabels.ReadSvg(path));
            if (labels.Length == 0) return;
            await restoringView;
            string script = PdfExternalCommentOverlay.Install(labels);
            for (int attempt = 0; attempt < 25 && !IsDisposed && navigationId == navigation; attempt++)
            {
                var result = await PdfViewportBridge.EvaluateAsync(web.CoreWebView2, script);
                if (result is { ValueKind: System.Text.Json.JsonValueKind.True }) return;
                await Task.Delay(100);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    internal async Task<bool> HasPreviousLocationAsync()
    {
        await initializingHistory;
        if (!ready || IsDisposed || web.CoreWebView2 is null) return false;
        var state = await PdfViewportBridge.EvaluateAsync(web.CoreWebView2, PdfLocationHistory.Peek);
        return state is { ValueKind: System.Text.Json.JsonValueKind.Object };
    }

    internal async Task GoBackAsync()
    {
        await initializingHistory;
        await restoringView;
        if (!ready || IsDisposed || web.CoreWebView2 is null) return;
        var result = await PdfViewportBridge.EvaluateAsync(web.CoreWebView2, PdfLocationHistory.Pop);
        if (result is not { ValueKind: System.Text.Json.JsonValueKind.Object } state) return;
        var position = System.Text.Json.JsonSerializer.Deserialize<PdfPageViewState>(state)!;
        CancelPageInput();
        restoringView = RestorePageViewAsync(position, navigationId);
        await restoringView;
        if (!IsDisposed)
        {
            try { await PdfViewportBridge.EvaluateAsync(web.CoreWebView2, PdfLocationHistory.PulseReturn); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            web.Focus();
        }
    }

    internal async Task<PdfPageViewState?> CapturePageViewAsync()
    {
        if (!ready || web.CoreWebView2 is null) return pendingView;
        try
        {
            await restoringView.WaitAsync(TimeSpan.FromSeconds(3));
            return await ReadPageViewAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    internal async Task<(int Page, int Count)> ReadPageStatusAsync()
    {
        if (!ready || web.CoreWebView2 is not { } core) return default;
        ulong navigation = navigationId;
        try
        {
            // Read the settled location and leave the renderer free to restore zoom and scroll.
            await restoringView;
            if (IsDisposed || !ready || navigationId != navigation || !Visible) return default;
            if (pageStatusNavigation != navigation && pageStatusSession is { } previous)
            {
                pageStatusSession = null;
                await DetachPageStatusAsync(core, previous);
            }
            pageStatusSession ??= await PdfViewportBridge.AttachAsync(core);
            pageStatusNavigation = navigation;
            if (pageStatusSession is not { } session) return default;
            var result = await PdfViewportBridge.EvaluateInSessionAsync(core, session, """
                (() => {
                    const viewport = window.viewer?.viewport_;
                    const count = viewport?.pageDimensions_?.length;
                    return count > 0 ? { page: viewport.getMostVisiblePage() + 1, count } : null;
                })()
                """);
            if (!IsDisposed && ready && navigationId == navigation &&
                result is { ValueKind: System.Text.Json.JsonValueKind.Object } status)
                return (status.GetProperty("page").GetInt32(), status.GetProperty("count").GetInt32());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (pageStatusSession is { } failedSession)
            {
                pageStatusSession = null;
                if (!IsDisposed) await DetachPageStatusAsync(core, failedSession);
            }
        }
        return default;
    }

    private static async Task DetachPageStatusAsync(CoreWebView2 core, string session)
    {
        try { await PdfViewportBridge.DetachAsync(core, session); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }

    private async Task<PdfPageViewState?> ReadPageViewAsync()
    {
        for (int attempt = 0; attempt < 10 && !IsDisposed && ready; attempt++)
        {
            var result = await PdfViewportBridge.EvaluateAsync(web.CoreWebView2, """
                (() => {
                    const v = window.viewer?.viewport_;
                    if (!v || !v.documentDimensions_) return null;
                    const page = v.getMostVisiblePage();
                    const rect = v.getPageScreenRect(page);
                    return {page, width: rect.width * devicePixelRatio,
                        centerX: (v.size.width / 2 - rect.x) / rect.width,
                        centerY: (v.size.height / 2 - rect.y) / rect.height};
                })()
                """);
            if (result is { ValueKind: System.Text.Json.JsonValueKind.Object } value)
            {
                int page = value.GetProperty("page").GetInt32();
                double width = value.GetProperty("width").GetDouble();
                if (page >= 0 && double.IsFinite(width) && width > 0)
                    return new(page, width, value.GetProperty("centerX").GetDouble(), value.GetProperty("centerY").GetDouble());
            }
            await Task.Delay(100);
        }
        return null;
    }

    private async Task RestorePageViewAsync(PdfPageViewState state, ulong navigation)
    {
        try
        {
            string data = System.Text.Json.JsonSerializer.Serialize(state);
            int stable = 0;
            for (int attempt = 0; attempt < 25 && !IsDisposed && navigationId == navigation; attempt++)
            {
                var result = await PdfViewportBridge.EvaluateAsync(web.CoreWebView2, $$"""
                    (() => {
                        const s = {{data}}, v = window.viewer?.viewport_;
                        if (!v?.documentDimensions_) return null;
                        let r = v.getPageScreenRect(s.Page);
                        if (!r || r.width <= 0) return null;
                        if (Math.abs(r.width * devicePixelRatio - s.Width) > 2) {
                            v.setZoom(v.getZoom() * s.Width / devicePixelRatio / r.width);
                            return false;
                        }
                        r = v.getPageScreenRect(s.Page);
                        v.scrollTo({x: v.position.x + r.x + r.width * s.CenterX - v.size.width / 2,
                            y: v.position.y + r.y + r.height * s.CenterY - v.size.height / 2});
                        return true;
                    })()
                    """);
                // Initial PDF parameters can reset zoom after NavigationCompleted.
                // Confirm it remains applied across several renderer updates.
                stable = result is { ValueKind: System.Text.Json.JsonValueKind.True } ? stable + 1 : 0;
                if (stable >= 3) return;
                await Task.Delay(100);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private void UpdatePageHint(string? error = null)
    {
        pageHint.Text = error ?? $"移動先: {pageInput.Text} ページ   Enterで移動 / Escで取消";
        pageHint.Visible = pageInput.IsActive;
        PositionPageHint();
        pageHint.BringToFront();
    }

    private void PositionPageHint() => pageHint.Location = new Point(Math.Max(8, ClientSize.Width - pageHint.Width - 16), 12);

    private void GoToPage(int page)
    {
        if (IsDisposed || Disposing || !ready) return;
        if (PageJumpRequested is not null) { PageJumpRequested.Invoke(page); return; }
        NavigateDocument(document, page);
    }

    internal void NavigateDocument(PdfDocument targetDocument, int page = 1, PdfPageViewState? state = null)
    {
        if (IsDisposed || Disposing) return;
        document = targetDocument;
        pendingView = state;
        navigationId = 0;
        findTerm = null;
        initialPage = page;
        CancelPageInput();
        if (web.CoreWebView2 is null) return;
        ready = false;
        // The built-in PDF viewer ignores fragment-only changes after loading.
        // A fresh document URI makes it honor the page parameter on every jump.
        var target = new UriBuilder(document.Uri)
        {
            Query = $"sarupdf_jump={Guid.NewGuid():N}",
            Fragment = $"toolbar=0&page={page}"
        }.Uri;
        web.CoreWebView2.Navigate(target.AbsoluteUri);
    }

    private void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && DocumentPath.IsSameDocument(uri, document)) return;
        e.Cancel = true;
        if (e.IsUserInitiated) RouteLink(e.Uri);
    }

    private void RouteLink(string target)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri)) return;
        if (uri.IsFile && string.Equals(Path.GetExtension(uri.LocalPath), ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            BeginInvoke(() => { if (!IsDisposed) OpenRequested?.Invoke(uri.LocalPath); });
        }
        else if (uri.Scheme is "https" or "http") OpenBrowser(uri);
    }

    private void OpenBrowser(Uri uri)
    {
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        { ShowFailure($"既定のブラウザーを開けませんでした。\n{ex.Message}", false); }
    }

    private void ShowFailure(string text, bool showRuntimeLink)
    {
        if (IsDisposed || Disposing) return;
        notice.Text = text;
        notice.Visible = true;
        notice.BringToFront();
        runtimeLink.Visible = showRuntimeLink;
        runtimeLink.BringToFront();
    }
}
