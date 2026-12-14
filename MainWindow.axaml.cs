using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LibVLCSharp.Shared;

namespace AzIPTV;

public partial class MainWindow : Window
{
    private const string ProjectWebsiteUrl = "https://github.com/azraelpc/aziptv/";
    private const string ProjectReleasesUrl = "https://github.com/azraelpc/aziptv/releases";
    private static readonly HttpClient UpdateHttp = CreateHttpClient(timeoutSeconds: 10);
    private static readonly HttpClient HlsProbeHttp = CreateHttpClient(timeoutSeconds: 10, useVlcUserAgent: true);

    private string _currentUrl = string.Empty;
    private string _currentChannelName = string.Empty;
    private Channel? _currentChannel;
    private XtreamConnectionInfo? _currentXtreamInfo;
    private string _currentXtreamPlaylistEntryId = string.Empty;
    private int _activePlaylistLoadId;
    private int _nextPlaylistLoadId;
    private string _currentListTitle = Program.AppDisplayName;
    private string _currentPlaylistId = string.Empty;
    private string? _loadingPlaylistTitle;
    private string? _loadingProgressText;
    private string _lastStatusMessage = "Ready";
    private System.Collections.Generic.Dictionary<string, int> _playCounts = new();
    private Channel? _pendingFavouriteChannel;
    private bool _isPlaylistLoading;
    private bool _updateAvailable;
    private bool _playbackEngineInitialized;
    private bool _initialPlaybackAttempted;
    private bool _startupAutoOpenedSidePanel;
    private HelpDialog? _helpDialog;

    // Circuit-breaker: pause playback after 10 consecutive failures within 30 s.
    private int      _consecutiveFails;
    private DateTime _firstFailTime = DateTime.MinValue;
    private const int    MaxConsecutiveFails  = 1000;
    private const double FailWindowSeconds    = 30;

    private LibVLC?      _libVlc;
    private MediaPlayer? _mediaPlayer;
    private Media?       _media;

    private bool             _isRecording;
    private bool             _confirmingClose;
    private string?          _recordingPath;
    private string           _recordingFolder = string.Empty;
    private DispatcherTimer? _recScheduleTimer;
    private DispatcherTimer? _recDurationTimer;
    private DispatcherTimer? _recCountdownTimer;
    private DateTime         _recEndTime;
    private DispatcherTimer? _recBlinkTimer;
    private DispatcherTimer? _recDiskTimer;
    private DispatcherTimer? _streamInfoTimer;
    private DateTime         _lastStreamInfoToggleUtc = DateTime.MinValue;
    private DispatcherTimer? _quitConfirmTimer;
    private bool             _recCloseWhenDone;
    private bool             _quitConfirmPending;
    private DateTime         _quitConfirmDeadlineUtc;

    // Volume state — owned here so rapid adjustments never race with LibVLC's getter.
    private int              _volume  = 100;
    private bool             _isMuted = false;
    private DispatcherTimer? _volumeOverlayTimer;
    private DispatcherTimer? _centeredMessageTimer;
    private DispatcherTimer? _nowPlayingTimer;
    private DispatcherTimer? _titleUpdateTimer;
    private int              _nowPlayingRequestId;
    private int              _playAttemptId;

    // VOD seek bar (additive Netflix model)
    private DispatcherTimer? _positionTimer;
    private DispatcherTimer? _seekCommitTimer;
    private long             _seekAccumulatorMs;
    private bool             _seekBarDragging;
    private bool             _currentStreamIsVod;
    private long             _lastObservedLengthMs;
    private bool             _observedDynamicLength;
    private bool?            _hlsManifestSuggestsVod;

    private static readonly string?[] AspectRatios =
        { null, "1:1", "4:3", "16:9", "20:9", "16:10", "2.21:1", "2.35:1", "2.39:1", "5:4" };
    private int _aspectRatioIndex = 0;

    // UI language ("en" or "es") + inline translation helper.
    private string _uiLang = "en";
    private string T(string en, string es) => _uiLang == "es" ? es : en;

    private static HttpClient CreateHttpClient(int timeoutSeconds, bool useVlcUserAgent = false)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        if (useVlcUserAgent)
            client.DefaultRequestHeaders.UserAgent.ParseAdd("VLC");
        return client;
    }

    public MainWindow()
    {
        PlaylistService.MigrateXtreamSecretsToPortableFormat();

        // Read last-played URL synchronously before InitializeComponent so
        // HwndCreated can start playback the moment the VLC surface is ready.
        var (_, _, lastStreamUrl, _) = PlaylistService.LoadSettings();
        _currentUrl = lastStreamUrl ?? string.Empty;
        _currentChannelName = PlaylistService.LoadLastChannelName();
        var lastChannelLogoUrl = PlaylistService.LoadLastChannelLogoUrl();
        if (!string.IsNullOrEmpty(_currentUrl))
        {
            var restoredName = string.IsNullOrWhiteSpace(_currentChannelName)
                ? UrlForDisplay(_currentUrl)
                : _currentChannelName;
            _currentChannel = new Channel(restoredName, _currentUrl, string.Empty, lastChannelLogoUrl);
        }
        var savedFolder = PlaylistService.LoadRecordingFolder();
        _recordingFolder = (!string.IsNullOrEmpty(savedFolder) && Directory.Exists(savedFolder))
            ? savedFolder
            : Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

        InitializeComponent();
        Title = Program.AppDisplayName;

        // Avalonia's Win32 platform is now initialised — safe to use Dispatcher.UIThread.
        AppLogger.MarkUiReady();

        // Wire status bar to logger — logger already marshals to UI thread.
        AppLogger.MessageLogged += OnLoggerMessage;

        VideoHost.HwndCreated += OnVideoHostCreated;

        VideoHost.VideoDoubleTapped   += ToggleFullScreen;
        VideoHost.VideoSingleTapped   += OnVideoSingleTapped;
        VideoHost.VideoContextMenu    += ShowContextMenu;
        VideoHost.VideoKeyPressed     += OnVideoKeyPressed;
        VideoHost.VideoMouseWheel    += delta => AdjustVolume(delta > 0 ? 5 : -5);
        VideoHost.VideoMiddleClicked += ToggleMute;

        SidePanel.ChannelSelected          += OnChannelSelected;
        SidePanel.PanelCloseRequested      += CloseSidePanel;
        SidePanel.ClearFavouritesRequested += async () => await ClearFavouritesAsync();
        SidePanel.GroupSelectionChanged    += group => PlaylistService.SaveLastGroup(group);

        // Strip WS_EX_TOPMOST from the Popup HWND each time it opens;
        // Avalonia forces all Popups to be system-topmost which we don't want.
        SidePanelPopup.Opened    += OnSidePanelPopupOpened;
        RecIndicatorPopup.Opened += OnRecIndicatorPopupOpened;
        MuteIndicatorPopup.Opened += OnMuteIndicatorPopupOpened;
        NowPlayingPopup.Opened   += OnNowPlayingPopupOpened;
        StreamInfoPopup.Opened   += OnStreamInfoPopupOpened;
        CenteredMessagePopup.Opened += OnCenteredMessagePopupOpened;

        // Wire seek bar pointer events so drag doesn't fight the position timer.
        // Use AddHandler with handledEventsToo:true because Avalonia's Slider marks
        // PointerPressed as Handled internally, which would suppress the plain += subscription.
        SeekBar.AddHandler(InputElement.PointerPressedEvent,
            new EventHandler<PointerPressedEventArgs>((_, _) => _seekBarDragging = true),
            RoutingStrategies.Bubble, handledEventsToo: true);
        SeekBar.AddHandler(InputElement.PointerReleasedEvent,
            new EventHandler<PointerReleasedEventArgs>((_, _) => { _seekBarDragging = false; CommitSeekBarPosition(); }),
            RoutingStrategies.Bubble, handledEventsToo: true);

        Closing += OnClosing;

        // Use tunneling strategy so Tab is intercepted before Avalonia's
        // focus-traversal system can consume it.
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnAnyPointerPressed, RoutingStrategies.Tunnel);

        // Defer playlist loading until the window is visible and the visual
        // tree is fully constructed — avoids crashes from UI calls too early.
        Opened += (_, _) =>
        {
            _uiLang = PlaylistService.LoadLanguage();
            ApplySavedTheme();
            ApplyLanguage();
            Dispatcher.UIThread.Post(EnsurePlaybackEngineInitialized, DispatcherPriority.Background);
            _ = LoadPlaylistOnStartupAsync();
            _ = CheckForUpdatesAsync();
        };

        // Keep SidePanel height in sync when the window is resized.
        SizeChanged += (_, _) =>
        {
            if (SidePanelPopup.IsOpen && VideoGrid.Bounds.Height > 0)
                SidePanel.Height = VideoGrid.Bounds.Height;
        };
    }

    // ── Theme toggle ──────────────────────────────────────────────────────

    private void ApplySavedTheme()
    {
        var theme = PlaylistService.LoadTheme();
        SetTheme(theme);
    }

    private void OnVideoHostCreated(IntPtr hwnd)
    {
        AppLogger.Log(T("Video surface ready", "Superficie de video lista"));
        if (_mediaPlayer is not null)
            _mediaPlayer.Hwnd = hwnd;
        TryResumeInitialStream();
    }

    private void EnsurePlaybackEngineInitialized()
    {
        if (_playbackEngineInitialized) return;
        try
        {
            _libVlc = new LibVLC("--http-user-agent=VLC", "--network-caching=2000");
            _mediaPlayer = new MediaPlayer(_libVlc);
            _mediaPlayer.Mute = false;
            _mediaPlayer.EndReached       += OnEndReached;
            _mediaPlayer.EncounteredError += OnPlaybackError;
            _mediaPlayer.Buffering        += OnBuffering;
            _mediaPlayer.Playing          += OnVlcPlaying;
            _mediaPlayer.Stopped          += OnVlcStopped;
            _mediaPlayer.Paused           += OnVlcPaused;
            _mediaPlayer.LengthChanged    += OnVlcLengthChanged;
            _playbackEngineInitialized = true;

            if (VideoHost.Hwnd != IntPtr.Zero)
                _mediaPlayer.Hwnd = VideoHost.Hwnd;

            TryResumeInitialStream();
        }
        catch (Exception ex)
        {
            AppLogger.LogException("LibVLC init", ex);
        }
    }

    private void TryResumeInitialStream()
    {
        if (_initialPlaybackAttempted || _mediaPlayer is null || VideoHost.Hwnd == IntPtr.Zero || string.IsNullOrEmpty(_currentUrl))
            return;

        _initialPlaybackAttempted = true;
        AppLogger.Log(T("Resuming last stream...", "Reanudando ultimo stream..."));
        PlayStream();
    }

    private void SetTheme(string theme)
    {
        Application.Current!.RequestedThemeVariant =
            theme == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
        // Button label always shows the other option (what you'll switch TO).
        ThemeButton.Content = theme == "Light" ? T("☀ Light", "☀ Claro") : T("🌙 Dark", "🌙 Oscuro");
    }

    private void OnThemeToggled(object? sender, RoutedEventArgs e)
    {
        var current = Application.Current!.RequestedThemeVariant;
        var next = current == ThemeVariant.Light ? "Dark" : "Light";
        SetTheme(next);
        PlaylistService.SaveTheme(next);
    }

    // ── Language ───────────────────────────────────────────────────────────

    private void OnLangClicked(object? sender, RoutedEventArgs e)
    {
        var restartQuitConfirmation = IsQuitConfirmationActive();
        _uiLang = _uiLang == "en" ? "es" : "en";
        PlaylistService.SaveLanguage(_uiLang);
        // Re-render theme button label with new language before full apply.
        var thm = Application.Current!.RequestedThemeVariant == ThemeVariant.Light ? "Light" : "Dark";
        SetTheme(thm);
        ApplyLanguage();
        if (restartQuitConfirmation)
            ArmQuitConfirmation();
    }

    private void ApplyLanguage()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(ApplyLanguage); return; }
        try
        {
            ChannelsButton.Content   = T("📺 Channels (Tab)", "📺 Canales (Tab)");
            FullscreenButton.Content = T("□  Fullscreen (F)",  "□  Pantalla (F)");
            LoadUrlButton.Content    = T("🌐 Load URL (U)",   "🌐 URL (U)");
            LoadFileButton.Content   = T("📁 Load File (L)", "📁 Archivo (L)");
            PinButton.Content        = T("📌 On Top",         "📌 Encima");
            HelpButton.Content       = T("❓ Help (H)",        "❓ Ayuda (H)");
            LangButton.Content       = _uiLang == "en" ? "EN" : "ES";
            MuteIndicatorText.Text   = T("🔇 Muted", "🔇 Silenciado");
            RefreshWebButton();
            PlayButton.Content = _mediaPlayer?.IsPlaying == true
                ? T("\u23F8  Pause (P)",  "\u23F8  Pausa (P)")
                : (_mediaPlayer?.State == VLCState.Paused && _mediaPlayer?.IsSeekable == true)
                    ? T("\u25B6  Resume (P)", "\u25B6  Reanudar (P)")
                    : T("\u25B6  Play (P)",   "\u25B6  Play (P)");
            if (_isRecording)
                RecButton.Content = T("⏹ STOP REC (R)", "⏹ STOP REC (R)");
            else if (_recScheduleTimer == null)
                RecButton.Content = T("⏺ REC (R)", "⏺ REC (R)");
            // else: keep the ⏳ scheduled text intact

            RefreshStatusText();
            SidePanel.SetLoadingState(_isPlaylistLoading, BuildLoadingChannelsMessage(_loadingPlaylistTitle));
        }
        catch (Exception ex) { AppLogger.LogException("ApplyLanguage", ex); }
    }

    // ── Help ──────────────────────────────────────────────────────────────

    private void OnHelpClicked(object? sender, RoutedEventArgs e) => ToggleHelp();

    private void OnWebClicked(object? sender, RoutedEventArgs e)
    {
        var url = _updateAvailable ? ProjectReleasesUrl : ProjectWebsiteUrl;
        _ = Task.Run(() => OpenExternalUrl(url));
    }

    private void ToggleHelp()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(ToggleHelp); return; }

        if (_helpDialog is not null)
        {
            _helpDialog.Close();
            return;
        }

        var dlg = new HelpDialog(_uiLang);
        _helpDialog = dlg;
        dlg.Closed += (_, _) =>
        {
            if (ReferenceEquals(_helpDialog, dlg))
                _helpDialog = null;
        };
        _ = dlg.ShowDialog(this);
    }

    // ── Startup ──────────────────────────────────────────────────────────────

    private async Task LoadPlaylistOnStartupAsync()
    {
        var (playlistUrl, playlistFile, _, activeXtreamPlaylistId) = PlaylistService.LoadSettings();
        var hasSavedHistory = PlaylistService.LoadUrlHistory().Count > 0 || PlaylistService.LoadXtreamHistory().Count > 0;

        if (!string.IsNullOrEmpty(activeXtreamPlaylistId))
        {
            var xtreamEntry = PlaylistService.FindXtreamHistoryEntry(activeXtreamPlaylistId);
            if (xtreamEntry is not null)
            {
                var loaded = await LoadXtreamPlaylistAsync(xtreamEntry, playFirst: false, showSidePanel: ShouldShowSidePanelForStartupLoad(), preservePlayback: true);
                if (loaded)
                    return;
            }
            else
            {
                PlaylistService.SaveSettings(playlistUrl, playlistFile, activeXtreamPlaylistId: string.Empty);
            }
        }

        if (!string.IsNullOrEmpty(playlistUrl))
        {
            ClearCurrentXtreamState();
            var listTitle = ResolveUrlListName(playlistUrl);
            AppLogger.Log(BuildLoadingPlaylistMessage(listTitle));
            var loadId = BeginPlaylistLoad(listTitle, preservePlayback: true);
            try
            {
                _currentPlaylistId = PlaylistService.GetPlaylistId(playlistUrl);
                _playCounts = PlaylistService.LoadPlayCounts(_currentPlaylistId);
                var totalSw = Stopwatch.StartNew();
                var progress = new Progress<ParseProgressUpdate>(u => OnPlaylistLoadProgress(loadId, listTitle, u));
                var result = await PlaylistService.LoadFromUrlAsync(playlistUrl, progress);
                AfterPlaylistLoaded(
                    result,
                    playFirst: false,
                    listTitle: listTitle,
                    showSidePanel: ShouldShowSidePanelForStartupLoad());
                totalSw.Stop();
                AppLogger.Log(BuildPlaylistLoadedSummary(result.Channels.Count, listTitle, totalSw.Elapsed));
            }
            catch (InvalidM3uContentException ex) { HandleUnavailablePlaylistContent(ex, listTitle); }
            catch (Exception ex) { AppLogger.Log(BuildPlaylistDownloadErrorMessage(ex, listTitle)); }
            finally { EndPlaylistLoad(); }
        }
        else if (!string.IsNullOrEmpty(playlistFile))
        {
            ClearCurrentXtreamState();
            var listTitle = Path.GetFileNameWithoutExtension(playlistFile);
            AppLogger.Log(BuildLoadingPlaylistMessage(listTitle));
            var loadId = BeginPlaylistLoad(listTitle, preservePlayback: true);
            try
            {
                _currentPlaylistId = PlaylistService.GetPlaylistId(playlistFile);
                _playCounts = PlaylistService.LoadPlayCounts(_currentPlaylistId);
                var totalSw = Stopwatch.StartNew();
                var progress = new Progress<ParseProgressUpdate>(u => OnPlaylistLoadProgress(loadId, listTitle, u));
                var result = await PlaylistService.LoadFromFileAsync(playlistFile, progress);
                AfterPlaylistLoaded(
                    result,
                    playFirst: false,
                    listTitle: listTitle,
                    showSidePanel: ShouldShowSidePanelForStartupLoad());
                totalSw.Stop();
                AppLogger.Log(BuildPlaylistLoadedSummary(result.Channels.Count, listTitle, totalSw.Elapsed));
            }
            catch (InvalidM3uContentException ex) { HandleUnavailablePlaylistContent(ex, listTitle); }
            catch (Exception ex) { AppLogger.LogException("startup playlist file", ex); }
            finally { EndPlaylistLoad(); }
        }
        else if (!hasSavedHistory)
        {
            ClearCurrentXtreamState();
            var defaultUrl = PlaylistService.FixedPlaylistUrl;
            var listTitle = ResolveUrlListName(defaultUrl);
            AppLogger.Log(BuildLoadingPlaylistMessage(listTitle));
            var loadId = BeginPlaylistLoad(listTitle, preservePlayback: true);
            try
            {
                _currentPlaylistId = PlaylistService.GetPlaylistId(defaultUrl);
                _playCounts = PlaylistService.LoadPlayCounts(_currentPlaylistId);
                var totalSw = Stopwatch.StartNew();
                var progress = new Progress<ParseProgressUpdate>(u => OnPlaylistLoadProgress(loadId, listTitle, u));
                var result = await PlaylistService.LoadFromUrlAsync(defaultUrl, progress);
                PlaylistService.SaveSettings(defaultUrl, string.Empty, activeXtreamPlaylistId: string.Empty);
                AfterPlaylistLoaded(
                    result,
                    playFirst: true,
                    listTitle: listTitle,
                    showSidePanel: true);
                totalSw.Stop();
                AppLogger.Log(BuildPlaylistLoadedSummary(result.Channels.Count, listTitle, totalSw.Elapsed));
            }
            catch (InvalidM3uContentException ex) { HandleUnavailablePlaylistContent(ex, listTitle); }
            catch (Exception ex) { AppLogger.Log(BuildPlaylistDownloadErrorMessage(ex, listTitle)); }
            finally { EndPlaylistLoad(); }
        }
        else
        {
            AppLogger.Log(T("No saved playlist. Use \"Load from URL\" or \"Load from File\" to load channels.",
                            "No hay lista guardada. Usa \"Cargar URL\" o \"Cargar Archivo\" para cargar canales."));
        }
    }

    private void SetLoadingState(bool loading, string? listTitle = null, string? progressText = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                _isPlaylistLoading = loading;
                _loadingPlaylistTitle = loading ? listTitle : null;
                _loadingProgressText = loading ? progressText : null;
                UpdatePlaylistLoadButtons();
                LoadUrlButton.Content    = loading ? T("⏳ Loading...", "⏳ Cargando...") : T("🌐 Load URL (U)", "🌐 URL (U)");
                LoadFileButton.Content   = loading ? T("⏳ Loading...", "⏳ Cargando...") : T("📁 Load File (L)", "📁 Archivo (L)");
                SidePanel.SetLoadingState(loading, BuildLoadingChannelsMessage(_loadingPlaylistTitle, _loadingProgressText));
                RefreshStatusText();
            }
            catch (Exception ex) { AppLogger.LogException("SetLoadingState", ex); }
        });
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            var html = await UpdateHttp.GetStringAsync(ProjectReleasesUrl);
            var latest = ParseLatestReleaseVersion(html);
            if (latest is null) return;

            _updateAvailable = IsVersionHigher(latest, Program.AppVersion);
            Dispatcher.UIThread.Post(RefreshWebButton);
        }
        catch
        {
            // Fail silently: keep the default WEB button when update detection is unavailable.
        }
    }

    private void RefreshWebButton()
    {
        WebButton.Content = _updateAvailable ? "Update!" : "WEB";
        ToolTip.SetTip(WebButton, _updateAvailable
            ? T("Open releases page", "Abrir p\u00e1gina de versiones")
            : T("Open project website", "Abrir web del proyecto"));
    }

    private static string? ParseLatestReleaseVersion(string html)
    {
        var match = Regex.Match(
            html,
            @"/azraelpc/aziptv/releases/tag/(?<version>v?\d+(?:\.\d+){1,3}[a-z]*)",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["version"].Value : null;
    }

    private static bool IsVersionHigher(string candidate, string current)
    {
        if (!TryParseVersion(candidate, out var candidateVersion)) return false;
        if (!TryParseVersion(current, out var currentVersion)) return false;
        return CompareVersions(candidateVersion, currentVersion) > 0;
    }

    private static int CompareVersions(ParsedVersion left, ParsedVersion right)
    {
        for (int i = 0; i < left.Parts.Length; i++)
        {
            var partCompare = left.Parts[i].CompareTo(right.Parts[i]);
            if (partCompare != 0)
                return partCompare;
        }

        return left.SuffixRank.CompareTo(right.SuffixRank);
    }

    private static bool TryParseVersion(string raw, out ParsedVersion version)
    {
        version = default;
        var normalized = raw.Trim();
        if (normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[1..];

        var match = Regex.Match(normalized, @"^(?<main>\d+(?:\.\d+){1,3})(?<suffix>[a-z]*)$", RegexOptions.IgnoreCase);
        if (!match.Success)
            return false;

        var split = match.Groups["main"].Value.Split('.');
        var parts = new int[4];
        for (int i = 0; i < split.Length; i++)
        {
            if (!int.TryParse(split[i], out parts[i]))
                return false;
        }

        version = new ParsedVersion(parts, ParseSuffixRank(match.Groups["suffix"].Value));
        return true;
    }

    private static int ParseSuffixRank(string suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix))
            return 0;

        var rank = 0;
        foreach (var ch in suffix.Trim().ToLowerInvariant())
        {
            if (ch is < 'a' or > 'z')
                return 0;
            rank = checked((rank * 26) + (ch - 'a' + 1));
        }

        return rank;
    }

    private readonly record struct ParsedVersion(int[] Parts, int SuffixRank);

    private static void OpenExternalUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private bool ShouldShowSidePanelForStartupLoad()
    {
        if (string.IsNullOrEmpty(_currentUrl))
            return true;

        return _mediaPlayer?.State switch
        {
            VLCState.Playing => false,
            VLCState.Opening => false,
            VLCState.Buffering => false,
            _ => true,
        };
    }

    private string BuildLoadingPlaylistMessage(string? listTitle)
        => string.IsNullOrWhiteSpace(listTitle)
            ? T("Loading playlist...", "Cargando lista...")
            : T($"Loading playlist: {listTitle}...", $"Cargando lista: {listTitle}...");

    private string BuildXtreamAuthenticatingMessage(string? listTitle)
        => string.IsNullOrWhiteSpace(listTitle)
            ? T("Authenticating Xtream Codes...", "Autenticando Xtream Codes...")
            : T($"Authenticating Xtream Codes: {listTitle}...", $"Autenticando Xtream Codes: {listTitle}...");

    private string BuildPlaylistDownloadErrorMessage(Exception ex, string? listTitle)
    {
        var target = string.IsNullOrWhiteSpace(listTitle)
            ? T("playlist", "lista")
            : T($"playlist {listTitle}", $"lista {listTitle}");
        return T($"Error: Can't download {target}: {DescribeDownloadError(ex)}",
                 $"Error: No se puede descargar {target}: {DescribeDownloadError(ex)}");
    }

    private string DescribeDownloadError(Exception ex)
    {
        if (ex is HttpRequestException { StatusCode: { } statusCode })
            return $"Error {(int)statusCode}.";

        if (ex is TaskCanceledException)
            return T("Request timed out.", "La solicitud expiró.");

        if (ex is HttpRequestException)
            return T("Connection failed.", "Fallo de conexión.");

        var message = (ex.Message ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(message))
            return T("Unknown error.", "Error desconocido.");

        message = message.Trim();
        return message.EndsWith('.') ? message : message + ".";
    }

    private string BuildPlaybackRequestErrorMessage(Exception ex, string? label)
    {
        var target = string.IsNullOrWhiteSpace(label)
            ? T("channel", "canal")
            : label;
        return T($"Playback error: {target}: {DescribeDownloadError(ex)}",
                 $"Error de reproducción: {target}: {DescribeDownloadError(ex)}");
    }

    private string BuildXtreamConnectionErrorMessage(Exception ex, string? listTitle)
    {
        var target = string.IsNullOrWhiteSpace(listTitle)
            ? T("Xtream Codes connection", "conexión Xtream Codes")
            : T($"Xtream Codes connection {listTitle}", $"conexión Xtream Codes {listTitle}");
        return T($"Error: Can't establish {target}: {DescribeDownloadError(ex)}",
                 $"Error: No se pudo establecer la {target}: {DescribeDownloadError(ex)}");
    }

    private string BuildXtreamAuthFailedMessage(string username)
        => T($"Incorrect password for user {username} on all hosts.",
             $"Contraseña incorrecta para el usuario {username} en todos los hosts.");

    private string BuildXtreamConnectedMessage(XtreamConnectionInfo info)
           => info.IsCached
              ? T($"Using cached Xtream channels for host \"{info.Protocol}://{info.Host}\" with user \"{info.Username}\".",
                  $"Usando canales Xtream en caché del host \"{info.Protocol}://{info.Host}\" con usuario \"{info.Username}\".")
              : T($"Connected to Xtream host \"{info.Protocol}://{info.Host}\" with user \"{info.Username}\".",
                  $"Conectado a Xtream al host \"{info.Protocol}://{info.Host}\" con usuario \"{info.Username}\".");

    private string BuildXtreamChannelListErrorMessage(XtreamPlaylistLoadException ex)
    {
        if (ex.EmptyChannelList)
        {
            return T($"Connected to Xtream host \"{ex.Host}\" with user \"{ex.Username}\", but the channel list is empty.",
                     $"Conectado a Xtream al host \"{ex.Host}\" con usuario \"{ex.Username}\", pero la lista de canales está vacía.");
        }

        if (ex.InnerException is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound })
        {
            return T($"Connected to Xtream host \"{ex.Host}\" with user \"{ex.Username}\", but the channel list returned Error 404.",
                     $"Conectado a Xtream al host \"{ex.Host}\" con usuario \"{ex.Username}\", pero la lista de canales devolvió Error 404.");
        }

        return T($"Connected to Xtream host \"{ex.Host}\" with user \"{ex.Username}\", but the channel list could not be loaded.",
                 $"Conectado a Xtream al host \"{ex.Host}\" con usuario \"{ex.Username}\", pero no se pudo cargar la lista de canales.");
    }

    private string BuildXtreamLoadedSummary(XtreamConnectionInfo info, int channelCount, TimeSpan elapsed)
    {
        var seconds = Math.Max(0.1, elapsed.TotalSeconds);
        var expiry = info.ExpiryDate is null ? string.Empty : T($" Expires {info.ExpiryDate.Value.LocalDateTime:yyyy-MM-dd HH:mm}.", $" Caduca {info.ExpiryDate.Value.LocalDateTime:yyyy-MM-dd HH:mm}.");
           return info.IsCached
              ? T($"Cached Xtream playlist {info.PlaylistName} loaded ({seconds:F1}s, {channelCount} items).{expiry}",
                  $"Lista Xtream en caché {info.PlaylistName} cargada ({seconds:F1}s, {channelCount} elementos).{expiry}")
              : T($"Xtream playlist {info.PlaylistName} loaded ({seconds:F1}s, {channelCount} items).{expiry}",
                  $"Lista Xtream {info.PlaylistName} cargada ({seconds:F1}s, {channelCount} elementos).{expiry}");
    }

    private string BuildLoadingChannelsMessage(string? listTitle, string? progressText = null)
        => string.IsNullOrWhiteSpace(listTitle)
            ? T($"Loading channels{progressText}...", $"Cargando canales{progressText}...")
            : T($"Loading channels: {listTitle}{progressText}...", $"Cargando canales: {listTitle}{progressText}...");

    private string BuildPlaylistLoadedSummary(int channelCount, string? listTitle, TimeSpan elapsed)
    {
        var seconds = Math.Max(0.1, elapsed.TotalSeconds);
        return string.IsNullOrWhiteSpace(listTitle)
            ? T($"Playlist loaded ({seconds:F1}s, {channelCount} channels).",
                $"Lista cargada ({seconds:F1}s, {channelCount} canales).")
            : T($"Playlist {listTitle} loaded ({seconds:F1}s, {channelCount} channels).",
                $"Lista {listTitle} cargada ({seconds:F1}s, {channelCount} canales).") ;
    }

    private void OnLoggerMessage(string msg)
    {
        _lastStatusMessage = msg;
        RefreshStatusText();
    }

    private void RefreshStatusText()
    {
        StatusText.Text = _isPlaylistLoading
            ? BuildLoadingChannelsListMessage(_loadingPlaylistTitle, _loadingProgressText)
            : IsQuitConfirmationActive()
                ? BuildQuitConfirmationMessage()
            : _lastStatusMessage;
    }

    private string BuildLoadingChannelsListMessage(string? listTitle, string? progressText = null)
        => string.IsNullOrWhiteSpace(listTitle)
            ? T($"Loading channels list{progressText}...", $"Cargando lista de canales{progressText}...")
            : T($"Loading channels list: {listTitle}{progressText}...", $"Cargando lista de canales: {listTitle}{progressText}...");

    private void OnPlaylistLoadProgress(string? listTitle, ParseProgressUpdate update)
    {
        OnPlaylistLoadProgress(_activePlaylistLoadId, listTitle, update);
    }

    private void OnPlaylistLoadProgress(int loadId, string? listTitle, ParseProgressUpdate update)
    {
        if (loadId == 0 || loadId != _activePlaylistLoadId) return;
        if (update.Fraction <= 0d) return;

        var percent = (int)Math.Clamp(Math.Round(update.Fraction * 100.0), 0, 100);
        var progressText = $" ({update.ParsedChannels} - {percent}%)";

        SetLoadingState(true, listTitle, progressText);
    }

    private int BeginPlaylistLoad(string? listTitle, bool preservePlayback = false)
    {
        var loadId = ++_nextPlaylistLoadId;
        _activePlaylistLoadId = loadId;
        if (!preservePlayback)
            UnloadCurrentPlayback();
        SidePanel.ClearChannels();
        ChannelVm.ClearLogoCache();
        _playCounts = new Dictionary<string, int>();
        _currentPlaylistId = string.Empty;
        _pendingFavouriteChannel = null;
        _startupAutoOpenedSidePanel = false;
        SetLoadingState(true, listTitle);
        return loadId;
    }

    private void UpdatePlaylistLoadButtons()
    {
        var enabled = _activePlaylistLoadId == 0 && !_isRecording;
        LoadUrlButton.IsEnabled = enabled;
        LoadFileButton.IsEnabled = enabled;
    }

    private bool CannotStartPlaylistLoad()
    {
        if (_isRecording)
        {
            AppLogger.Log(T("Stop recording before loading a playlist.", "Detén la grabación antes de cargar una lista."));
            return true;
        }
        if (_activePlaylistLoadId != 0)
        {
            AppLogger.Log(T("A playlist is already loading.", "Ya se está cargando una lista."));
            return true;
        }
        return false;
    }

    private void EndPlaylistLoad()
    {
        _activePlaylistLoadId = 0;
        SetLoadingState(false);
    }

    // ── Playback ──────────────────────────────────────────────────────────────

    private void UnloadCurrentPlayback()
    {
        ++_playAttemptId;
        ++_nowPlayingRequestId;
        _currentUrl = string.Empty;
        _currentChannel = null;
        _currentChannelName = string.Empty;
        _currentListTitle = Program.AppDisplayName;
        ClearCurrentXtreamState();
        _mediaPlayer?.Stop();
        if (_mediaPlayer is not null)
            _mediaPlayer.Media = null;
        _media?.Dispose();
        _media = null;
        HideVodBar();
        ResetPlaybackKindState();
        _nowPlayingTimer?.Stop();
        _nowPlayingTimer = null;
        NowPlayingPopup.Close();
        NowPlayingText.Text = string.Empty;
        NowPlayingLogo.Source = null;
        NowPlayingLogo.IsVisible = false;
        NowPlayingLogoFallback.IsVisible = true;
        StopStreamInfo();
        StreamInfoText.Text = string.Empty;
        PlayButton.Content = T("\u25B6  Play (P)", "\u25B6  Play (P)");
        UpdateTitle();
    }

    private static string UrlForDisplay(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return uri.Host;
        return url;
    }

    private void PlayStream()
    {
        if (_libVlc is null || _mediaPlayer is null || string.IsNullOrEmpty(_currentUrl)) return;
        var libVlc = _libVlc;
        var mediaPlayer = _mediaPlayer;
        var playUrl = _currentUrl;
        var playLabel = string.IsNullOrEmpty(_currentChannelName) ? UrlForDisplay(playUrl) : _currentChannelName;
        var playAttemptId = ++_playAttemptId;
        AppLogger.Log(T($"Playing: {playLabel}", $"Reproduciendo: {playLabel}"));
        try
        {
            ResetPlaybackKindState();
            _ = StartPlaybackAsync(libVlc, mediaPlayer, playUrl, playLabel, playAttemptId);
        }
        catch (Exception ex) { AppLogger.LogException("PlayStream", ex); }
    }

    private async Task StartPlaybackAsync(LibVLC libVlc, MediaPlayer mediaPlayer, string url, string label, int playAttemptId)
    {
        try
        {
            if (playAttemptId != _playAttemptId || !string.Equals(url, _currentUrl, StringComparison.Ordinal))
                return;

            // Do not preflight or re-validate the channel URL with HttpClient.
            // IPTV servers frequently use 302/303/307 redirects and a preflight
            // can behave differently from VLC. LibVLC is already configured below
            // with the VLC user agent, cookies and referrer, and should handle the
            // stream and all redirects directly.
            _ = ProbeCurrentStreamKindAsync(url);
            _media?.Dispose();
            _media = new Media(libVlc, new Uri(url));
            if (_isRecording && !string.IsNullOrEmpty(_recordingPath))
            {
                var actualPath = GetUniqueRecordingPath(_recordingPath);
                var safePath   = actualPath.Replace('\\', '/');
                _media.AddOption($":sout=#duplicate{{dst=display,dst=std{{access=file,mux=ts,dst={safePath}}}}}");
                _media.AddOption(":sout-keep");
            }
            if (Uri.TryCreate(url, UriKind.Absolute, out var playableUri)
                && playableUri.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                _media.AddOption(":http-user-agent=VLC/3.0.21");
                _media.AddOption(":http-forward-cookies");
                _media.AddOption($":http-referrer={playableUri.GetLeftPart(UriPartial.Authority)}");
                _media.AddOption(":http-reconnect");
            }
            PlaylistService.SaveLastStreamUrl(url);
            PlaylistService.SaveLastChannelName(_currentChannelName);
            PlaylistService.SaveLastChannelLogoUrl(_currentChannel?.LogoUrl ?? string.Empty);
            mediaPlayer.Play(_media);
        }
        catch (InvalidM3uContentException ex)
        {
            if (playAttemptId == _playAttemptId && string.Equals(url, _currentUrl, StringComparison.Ordinal))
                HandleUnavailablePlaylistContent(ex, label);
        }
        catch (HttpRequestException ex)
        {
            if (playAttemptId == _playAttemptId && string.Equals(url, _currentUrl, StringComparison.Ordinal))
                AppLogger.Log(BuildPlaybackRequestErrorMessage(ex, label));
        }
        catch (Exception ex) { AppLogger.LogException("PlayStream", ex); }
    }

    private void PlayChannelUrl(string url)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { PlayChannelUrl(url); }
                catch (Exception ex) { AppLogger.LogException("PlayChannelUrl", ex); }
            });
            return;
        }
        _currentUrl = url;
        // Reset failure counter when the user explicitly changes channel.
        _consecutiveFails = 0;
        PlayStream();
    }

    private void OnEndReached(object? sender, EventArgs e)
    {
        // VLC fires this on its own thread — never access UI controls here directly.
        var playAttemptId = Volatile.Read(ref _playAttemptId);
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (playAttemptId != _playAttemptId || string.IsNullOrEmpty(_currentUrl)) return;
                {
                    var label = string.IsNullOrEmpty(_currentChannelName) ? UrlForDisplay(_currentUrl) : _currentChannelName;
                    AppLogger.Log(T($"Loop: restarting {label}", $"Bucle: reiniciando {label}"));
                    PlayStream();
                }
            }
            catch (Exception ex) { AppLogger.LogException("OnEndReached", ex); }
        });
    }

    private void OnPlaybackError(object? sender, EventArgs e)
    {
        // Fired on a VLC thread — marshal to UI thread.
        var playAttemptId = Volatile.Read(ref _playAttemptId);
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (playAttemptId != _playAttemptId || string.IsNullOrEmpty(_currentUrl)) return;
                var label = string.IsNullOrEmpty(_currentChannelName) ? UrlForDisplay(_currentUrl) : _currentChannelName;

                // Update sliding failure window.
                var now = DateTime.UtcNow;
                if ((now - _firstFailTime).TotalSeconds > FailWindowSeconds)
                {
                    _consecutiveFails = 0;
                    _firstFailTime    = now;
                }
                _consecutiveFails++;

                    AppLogger.Log(T($"Playback error ({_consecutiveFails}): {label}",
                                    $"Error de reproducción ({_consecutiveFails}): {label}"));

                if (_consecutiveFails >= MaxConsecutiveFails)
                {
                    _consecutiveFails = 0;
                    _firstFailTime    = DateTime.MinValue;
                    if (_isRecording)
                    {
                        AppLogger.Log(T("Too many failures - retrying (recording active)...",
                                        "Demasiados fallos - reintentando (grabación activa)..."));
                    }
                    else
                    {
                        AppLogger.Log(T("Too many failures - playback paused.",
                                        "Demasiados fallos - reproducción en pausa."));
                        _mediaPlayer?.Stop();
                        return;
                    }
                }

                // Auto-retry after 500 ms.
                {
                    AppLogger.Log(T("Retrying in 500 ms...", "Reintentando en 500 ms..."));
                    var retryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    retryTimer.Tick += (_, _) =>
                    {
                        retryTimer.Stop();
                        try
                        {
                            if (playAttemptId == _playAttemptId) PlayStream();
                        }
                        catch (Exception ex) { AppLogger.LogException("RetryPlayStream", ex); }
                    };
                    retryTimer.Start();
                }
            }
            catch (Exception ex) { AppLogger.LogException("OnPlaybackError", ex); }
        });
    }

    private void OnBuffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        // Only log notable buffering events (start=0% and end=100%) to avoid spam.
        if (e.Cache == 0f || e.Cache == 100f)
        {
            var playAttemptId = Volatile.Read(ref _playAttemptId);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (playAttemptId != _playAttemptId || string.IsNullOrEmpty(_currentUrl)) return;
                    var label = string.IsNullOrEmpty(_currentChannelName) ? UrlForDisplay(_currentUrl) : _currentChannelName;
                    var state = e.Cache == 0f
                        ? T("Buffering...", "Buffering...")
                        : T("Buffering complete", "Buffering completado");
                    AppLogger.Log($"{state}: {label}");
                }
                catch (Exception ex) { AppLogger.LogException("OnBuffering", ex); }
            });
        }
    }

    private async Task ClearFavouritesAsync()
    {
        bool confirmed = false;
        var dlg = new Window
        {
            Title                 = T("Clear Favourites", "Borrar Favoritos"),
            Width                 = 340,
            SizeToContent         = SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Padding               = new Thickness(16, 14),
        };
        var yesBtn = new Button { Content = T("Clear", "Borrar"),   HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 0) };
        var noBtn  = new Button { Content = T("Cancel", "Cancelar"), HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(4, 0, 0, 0) };
        yesBtn.Click += (_, _) => { confirmed = true; dlg.Close(); };
        noBtn.Click += (_, _) => dlg.Close();
        var btnRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetColumn(yesBtn, 0);
        Grid.SetColumn(noBtn,  1);
        btnRow.Children.Add(yesBtn);
        btnRow.Children.Add(noBtn);
        var root = new StackPanel();
        root.Children.Add(new TextBlock
        {
            Text = T("Clear the Favourites list?",
                     "\u00bfSeguro que quieres vaciar la lista?"),
        });
        root.Children.Add(btnRow);
        dlg.Content = root;
        await dlg.ShowDialog(this);
        if (!confirmed) return;

        _playCounts.Clear();
        PlaylistService.SavePlayCounts(_currentPlaylistId, _playCounts);
        SidePanel.UpdatePlayCounts(_playCounts);
        ShowActionFeedback(T("Favourites cleared", "Favoritos borrados"));
    }

    private void OnChannelSelected(Channel channel)
    {
        AppLogger.Log(T($"Channel selected: {channel.Name}", $"Canal seleccionado: {channel.Name}"));
        _currentChannel = channel;
        _currentChannelName       = channel.Name;
        _pendingFavouriteChannel  = channel;
        UpdateTitle();
        PlayChannelUrl(channel.Url);
    }

    // ── Button handlers ───────────────────────────────────────────────────────

    private void OnChannelsClicked(object? sender, RoutedEventArgs e) => ToggleSidePanel();

    private void OnPlayClicked(object? sender, RoutedEventArgs e)
    {
        if (_mediaPlayer is null) return;
        if (_mediaPlayer.IsPlaying)
            _mediaPlayer.Pause(); // freeze on last frame instead of white window
        else if (_mediaPlayer.State == VLCState.Paused && _currentStreamIsVod)
            _mediaPlayer.Play();  // resume VOD from paused position
        else
            PlayStream();
    }

    private void OnVlcPlaying(object? sender, EventArgs e)
    {
        var playAttemptId = Volatile.Read(ref _playAttemptId);
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (playAttemptId != _playAttemptId || string.IsNullOrEmpty(_currentUrl)) return;
                if (_mediaPlayer is not null)
                    _mediaPlayer.Mute = _isMuted;
                PlayButton.Content = T("\u23F8  Pause (P)", "\u23F8  Pausa (P)");
                // Debounce: cancel any pending update before scheduling a new one.
                _titleUpdateTimer?.Stop();
                _titleUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                _titleUpdateTimer.Tick += (_, _) => { _titleUpdateTimer!.Stop(); _titleUpdateTimer = null; UpdateTitle(); };
                _titleUpdateTimer.Start();
                RefreshPlaybackKind();
                // Increment play count for user-initiated channel selections (live streams only).
                if (_pendingFavouriteChannel is Channel fav && !string.IsNullOrEmpty(_currentPlaylistId)
                    && !_currentStreamIsVod)
                {
                    _pendingFavouriteChannel = null;
                    var id = PlaylistService.GetChannelId(fav.Url);
                    _playCounts[id] = _playCounts.TryGetValue(id, out var cnt) ? cnt + 1 : 1;
                    PlaylistService.SavePlayCounts(_currentPlaylistId, _playCounts);
                    SidePanel.UpdatePlayCounts(_playCounts);
                }
                else if (_currentStreamIsVod)
                {
                    _pendingFavouriteChannel = null; // VOD — don't count
                }

                ShowNowPlayingOverlay();

                if (_startupAutoOpenedSidePanel && SidePanelPopup.IsOpen)
                {
                    _startupAutoOpenedSidePanel = false;
                    CloseSidePanel();
                }
            }
            catch (Exception ex) { AppLogger.LogException("OnVlcPlaying", ex); }
        });
    }

    private void OnVlcStopped(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            try
            {
                PlayButton.Content = T("\u25B6  Play (P)", "\u25B6  Play (P)");
                HideVodBar();
                ResetPlaybackKindState();
            }
            catch (Exception ex) { AppLogger.LogException("OnVlcStopped", ex); }
        });

    private void OnVlcPaused(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            try
            {
                PlayButton.Content = _currentStreamIsVod
                    ? T("\u25B6  Resume (P)", "\u25B6  Reanudar (P)")
                    : T("\u25B6  Play (P)",   "\u25B6  Play (P)");
            }
            catch (Exception ex) { AppLogger.LogException("OnVlcPaused", ex); }
        });

    private void OnVlcLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            try
            {
                RefreshPlaybackKind(e.Length);
            }
            catch (Exception ex) { AppLogger.LogException("OnVlcLengthChanged", ex); }
        });

    private void ResetPlaybackKindState()
    {
        _currentStreamIsVod = false;
        _lastObservedLengthMs = 0;
        _observedDynamicLength = false;
        _hlsManifestSuggestsVod = null;
    }

    private void RefreshPlaybackKind(long candidateLength = 0)
    {
        var isVod = DetermineIsVod(candidateLength);
        _currentStreamIsVod = isVod;

        if (isVod)
        {
            var effectiveLength = candidateLength > 0 ? candidateLength : _mediaPlayer?.Length ?? 0;
            if (effectiveLength > 0)
                ShowVodBar(effectiveLength);
        }
        else
        {
            HideVodBar();
        }
    }

    private bool DetermineIsVod(long candidateLength = 0)
    {
        if (_mediaPlayer is null || !_mediaPlayer.IsSeekable)
            return false;

        var length = candidateLength > 0 ? candidateLength : _mediaPlayer.Length;
        if (length <= 0)
            return false;

        if (IsLikelyLiveUrl(_currentUrl))
            return false;

        if (IsLikelyHlsUrl(_currentUrl))
        {
            if (_hlsManifestSuggestsVod != true)
                return false;
        }

        if (_lastObservedLengthMs > 0 && length > _lastObservedLengthMs + 15_000)
            _observedDynamicLength = true;
        _lastObservedLengthMs = Math.Max(_lastObservedLengthMs, length);

        if (_observedDynamicLength)
            return false;

        return true;
    }

    private static bool IsLikelyLiveUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        var scheme = uri.Scheme.ToLowerInvariant();
        return scheme is "udp" or "rtp" or "rtsp" or "rtmp" or "mms" or "mmsh" or "mmst";
    }

    private static bool IsLikelyHlsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!uri.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return false;

        var path = uri.AbsolutePath;
        return path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ProbeCurrentStreamKindAsync(string url)
    {
        if (!IsLikelyHlsUrl(url))
            return;

        bool? hlsIsVod = null;
        try
        {
            hlsIsVod = await ProbeHlsManifestIsVodAsync(url);
        }
        catch
        {
            return;
        }

        if (hlsIsVod is null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!string.Equals(url, _currentUrl, StringComparison.Ordinal))
                return;

            _hlsManifestSuggestsVod = hlsIsVod;
            RefreshPlaybackKind();
        });
    }

    private static async Task<bool?> ProbeHlsManifestIsVodAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;

        using var response = await HlsProbeHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(content))
            return null;

        return await ProbeHlsManifestContentIsVodAsync(uri, content, depth: 0);
    }

    private static async Task<bool?> ProbeHlsManifestContentIsVodAsync(Uri uri, string content, int depth)
    {
        if (content.Contains("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase)
            || content.Contains("#EXT-X-PLAYLIST-TYPE:VOD", StringComparison.OrdinalIgnoreCase))
            return true;

        if (content.Contains("#EXT-X-PLAYLIST-TYPE:EVENT", StringComparison.OrdinalIgnoreCase))
            return false;

        var lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        bool isMaster = lines.Any(l => l.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase));
        if (!isMaster)
            return false;

        if (depth >= 1)
            return false;

        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
                continue;

            for (int j = i + 1; j < lines.Length; j++)
            {
                var candidate = lines[j].Trim();
                if (candidate.Length == 0 || candidate.StartsWith('#'))
                    continue;

                var nextUri = new Uri(uri, candidate);
                using var response = await HlsProbeHttp.GetAsync(nextUri, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var nestedContent = await response.Content.ReadAsStringAsync();
                return await ProbeHlsManifestContentIsVodAsync(nextUri, nestedContent, depth + 1);
            }
        }

        return false;
    }

    // ── VOD seek bar ──────────────────────────────────────────────────────────

    private void ShowVodBar(long totalMs)
    {
        TotalTimeText.Text = FormatTime(totalMs);
        VodBar.IsVisible   = true;
        _positionTimer?.Stop();
        _positionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _positionTimer.Tick += (_, _) => UpdateSeekBar();
        _positionTimer.Start();
    }

    private void HideVodBar()
    {
        VodBar.IsVisible = false;
        _positionTimer?.Stop();
        _positionTimer = null;
        _seekCommitTimer?.Stop();
        _seekCommitTimer   = null;
        _seekAccumulatorMs = 0;
        _seekBarDragging   = false;
        CurrentTimeText.Text = "0:00";
        TotalTimeText.Text   = "0:00";
        SeekBar.Value        = 0;
    }

    private void UpdateSeekBar()
    {
        if (_mediaPlayer is null || _seekBarDragging) return;
        var time   = _mediaPlayer.Time;
        var length = _mediaPlayer.Length;
        if (length > 0)
        {
            SeekBar.Value        = (double)time / length;
            CurrentTimeText.Text = FormatTime(time);
        }
    }

    private void CommitSeekBarPosition()
    {
        if (_mediaPlayer is null) return;
        _mediaPlayer.Position = (float)SeekBar.Value;
    }

    private static string FormatTime(long ms)
    {
        if (ms <= 0) return "0:00";
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}"
            : $"{t.Minutes}:{t.Seconds:D2}";
    }

    private void OnFullscreenClicked(object? sender, RoutedEventArgs e) => ToggleFullScreen();

    private void OnPinToggled(object? sender, RoutedEventArgs e)
    {
        Topmost = PinButton.IsChecked == true;
        AppLogger.Log(Topmost
            ? T("Pinned - always on top", "Fijado - siempre encima")
            : T("Unpinned", "Desfijado"));
    }

    private void OnSeekBackClicked(object? sender, RoutedEventArgs e)    => AccumulateSeek(-5_000);
    private void OnSeekForwardClicked(object? sender, RoutedEventArgs e) => AccumulateSeek(5_000);

    private void AccumulateSeek(long deltaMs)
    {
        if (_mediaPlayer is null || !_currentStreamIsVod) return;
        _seekAccumulatorMs += deltaMs;
        _seekCommitTimer?.Stop();
        _seekCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _seekCommitTimer.Tick += (_, _) =>
        {
            _seekCommitTimer!.Stop();
            _seekCommitTimer = null;
            if (_mediaPlayer is not null)
            {
                var newTime = Math.Clamp(_mediaPlayer.Time + _seekAccumulatorMs, 0, _mediaPlayer.Length);
                _mediaPlayer.Time = newTime;
            }
            _seekAccumulatorMs = 0;
        };
        _seekCommitTimer.Start();
        var absS  = Math.Abs(_seekAccumulatorMs / 1000);
        var label = _seekAccumulatorMs >= 0 ? $"\u23e9 +{absS}s" : $"\u23ea -{absS}s";
        ShowCenteredMessage(label, durationSeconds: 0.8);
    }

    private async void OnRecClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_isRecording) { StopRecording(); return; }
            if (_recScheduleTimer != null) { CancelSchedule(); return; }

            var dlg = new RecordingScheduleDialog(_uiLang, _recordingFolder);
            await dlg.ShowDialog(this);
            if (dlg.Result is null) return;

            if (!string.IsNullOrEmpty(dlg.RecordingFolder) && dlg.RecordingFolder != _recordingFolder)
            {
                _recordingFolder = dlg.RecordingFolder;
                PlaylistService.SaveRecordingFolder(_recordingFolder);
            }

            _recCloseWhenDone = dlg.Result.CloseWhenDone;
            var delay = dlg.Result.StartAt - DateTime.Now;
            if (delay > TimeSpan.FromSeconds(1))
            {
                RecButton.Content = $"\u23F3 REC {dlg.Result.StartAt:HH:mm} (R)";
                ShowActionFeedback(_uiLang == "es"
                    ? $"Grabaci\u00f3n programada a las {dlg.Result.StartAt:HH:mm}"
                    : $"Recording scheduled for {dlg.Result.StartAt:HH:mm}");
                var scheduledDuration = dlg.Result.Duration;
                _recScheduleTimer = new DispatcherTimer { Interval = delay };
                _recScheduleTimer.Tick += async (_, _) =>
                {
                    _recScheduleTimer?.Stop();
                    _recScheduleTimer = null;
                    await StartRecordingAsync(scheduledDuration);
                };
                _recScheduleTimer.Start();
            }
            else
            {
                await StartRecordingAsync(dlg.Result.Duration);
            }
        }
        catch (Exception ex) { AppLogger.LogException("OnRecClicked", ex); }
    }

    private void CancelSchedule()
    {
        _recScheduleTimer?.Stop();
        _recScheduleTimer = null;
        _recCloseWhenDone = false;
        RecButton.Content = T("\u23FA REC (R)", "\u23FA REC (R)");
        ShowActionFeedback(T("Recording schedule cancelled", "Grabaci\u00f3n cancelada"));
    }

    private async Task StartRecordingAsync(TimeSpan? duration = null)
    {
        if (string.IsNullOrEmpty(_currentUrl))
        {
            AppLogger.Log(T("No stream is playing - nothing to record.",
                            "No hay ningun stream reproduciendose - nada para grabar."));
            return;
        }
        var recordingUrl = _currentUrl;

        // Use saved folder silently; prompt only when missing/gone.
        if (string.IsNullOrEmpty(_recordingFolder) || !Directory.Exists(_recordingFolder))
        {
            var top     = TopLevel.GetTopLevel(this)!;
            var folders = await top.StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = "Select Recording Folder" });
            if (folders.Count == 0) return;
            var picked = folders[0].TryGetLocalPath();
            if (string.IsNullOrEmpty(picked)) return;
            _recordingFolder = picked;
            PlaylistService.SaveRecordingFolder(picked);
        }

        if (!string.Equals(recordingUrl, _currentUrl, StringComparison.Ordinal))
        {
            AppLogger.Log(T("The channel changed before recording started.",
                            "El canal cambió antes de iniciar la grabación."));
            return;
        }

        var filename   = $"rec_{DateTime.Now:yyyyMMdd_HHmmss}.ts";
        _recordingPath = Path.Combine(_recordingFolder, filename);
        _isRecording   = true;
        UpdatePlaylistLoadButtons();
        RecButton.Content = T("⏹ STOP REC (R)", "⏹ STOP REC (R)");
        AppLogger.Log(T($"Recording started: {filename}", $"Grabación iniciada: {filename}"));
        StartRecIndicator();

        if (duration.HasValue)
        {
            AppLogger.Log(T($"Recording duration: {(int)duration.Value.TotalHours}h {duration.Value.Minutes:D2}min",
                            $"Duración de grabación: {(int)duration.Value.TotalHours}h {duration.Value.Minutes:D2}min"));
            _recDurationTimer = new DispatcherTimer { Interval = duration.Value };
            _recDurationTimer.Tick += (_, _) =>
            {
                _recDurationTimer?.Stop();
                _recDurationTimer = null;
                StopRecording();
                if (_recCloseWhenDone) Close();
            };
            _recDurationTimer.Start();

            _recEndTime = DateTime.Now + duration.Value;
            _recCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _recCountdownTimer.Tick += (_, _) =>
            {
                var remaining = _recEndTime - DateTime.Now;
                if (remaining <= TimeSpan.Zero) { _recCountdownTimer?.Stop(); _recCountdownTimer = null; return; }
                RecButton.Content = remaining.TotalHours >= 1
                    ? $"\u23f9 STOP  {(int)remaining.TotalHours}:{remaining.Minutes:D2}:{remaining.Seconds:D2} (R)"
                    : $"\u23f9 STOP  {remaining.Minutes:D2}:{remaining.Seconds:D2} (R)";
            };
            _recCountdownTimer.Start();
        }

        // Restart the stream with the sout recording chain.
        PlayStream();
    }

    private void StartRecIndicator()
    {
        RecDot.Opacity = 1.0;
        UpdateRecDiskSpace();
        RecIndicatorPopup.Open();
        bool dotOn = true;
        _recBlinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _recBlinkTimer.Tick += (_, _) =>
        {
            dotOn = !dotOn;
            RecDot.Opacity = dotOn ? 1.0 : 0.15;
        };
        _recBlinkTimer.Start();
        // Update disk space every 10 s — DriveInfo is a fast kernel stat, no I/O.
        _recDiskTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _recDiskTimer.Tick += (_, _) => UpdateRecDiskSpace();
        _recDiskTimer.Start();
    }

    private void StopRecIndicator()
    {
        _recBlinkTimer?.Stop();
        _recBlinkTimer = null;
        _recDiskTimer?.Stop();
        _recDiskTimer = null;
        RecDot.Opacity = 1.0;
        RecIndicatorPopup.Close();
    }

    private void UpdateRecDiskSpace()
    {
        try
        {
            var root = Path.GetPathRoot(_recordingFolder);
            if (string.IsNullOrEmpty(root)) return;
            var drive = new System.IO.DriveInfo(root);
            long free = drive.AvailableFreeSpace;
            string label = free >= 1_073_741_824L
                ? $"Free: {free / 1_073_741_824d:0.0} GB"
                : $"Free: {free / 1_048_576d:0} MB";
            RecDiskText.Text = label;
        }
        catch { RecDiskText.Text = string.Empty; }
    }

    private void StopRecording()
    {
        _recDurationTimer?.Stop();
        _recDurationTimer = null;
        _recCountdownTimer?.Stop();
        _recCountdownTimer = null;
        StopRecIndicator();
        var folder     = Path.GetDirectoryName(_recordingPath);
        _isRecording   = false;
        UpdatePlaylistLoadButtons();
        _recordingPath = null;
        RecButton.Content = T("⏺ REC (R)", "⏺ REC (R)");
        AppLogger.Log(T("Recording stopped.", "Grabación detenida."));

        // Restart without the sout chain.
        PlayStream();

        // Open the recording folder in Explorer.
        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
            }
            catch (Exception ex) { AppLogger.LogException("OpenRecordingFolder", ex); }
        }
    }

    private static string GetUniqueRecordingPath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir      = Path.GetDirectoryName(path) ?? ".";
        var nameBase = Path.GetFileNameWithoutExtension(path);
        var ext      = Path.GetExtension(path);
        for (int i = 1; i <= 9999; i++)
        {
            var candidate = Path.Combine(dir, $"{nameBase}_{i:D3}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }

    private void UpdateTitle()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(UpdateTitle); return; }
        var title = _currentListTitle;
        if (!string.IsNullOrEmpty(_currentChannelName))
            title += $" - {_currentChannelName}";
        if (_mediaPlayer is not null)
        {
            uint w = 0, h = 0;
            _mediaPlayer.Size(0, ref w, ref h);
            var fps = _mediaPlayer.Fps;
            if (w > 0 && h > 0)
                title += fps > 0 ? $" - {w}x{h}@{(int)Math.Round(fps)}" : $" - {w}x{h}";
        }
        Title = title;
    }

    private string GetCurrentPlaylistNameForInfo()
    {
        var prefix = Program.AppDisplayName + " - ";
        return _currentListTitle.StartsWith(prefix, StringComparison.Ordinal)
            ? _currentListTitle[prefix.Length..]
            : string.Empty;
    }

    private async void OnLoadFromUrlClicked(object? sender, RoutedEventArgs e)
    {
        if (CannotStartPlaylistLoad()) return;
        var dialog = new UrlInputDialog();
        var selection = await dialog.ShowDialog<PlaylistDialogSelection?>(this);
        if (selection is null) return;
        if (CannotStartPlaylistLoad()) return;

        if (selection.IsXtream)
        {
            var entry = selection.XtreamEntry ?? PlaylistService.FindXtreamHistoryEntry(selection.XtreamEntryId!);
            if (entry is null)
            {
                ShowCenteredMessage(T("The selected Xtream playlist no longer exists.", "La lista Xtream seleccionada ya no existe."));
                return;
            }

            await LoadXtreamPlaylistAsync(entry, playFirst: true, showSidePanel: true);
            return;
        }

        var url = selection.Url;
        if (string.IsNullOrWhiteSpace(url)) return;

        var listTitle = ResolveUrlListName(url);

        AppLogger.Log(BuildLoadingPlaylistMessage(listTitle));
        var loadId = BeginPlaylistLoad(listTitle);
        try
        {
            PlaylistService.ClearLastStream();
            var totalSw = Stopwatch.StartNew();
            var progress = new Progress<ParseProgressUpdate>(u => OnPlaylistLoadProgress(loadId, listTitle, u));
            var result = await PlaylistService.LoadFromUrlAsync(url, progress);
            ClearCurrentXtreamState();
            PlaylistService.SaveSettings(url, string.Empty, activeXtreamPlaylistId: string.Empty);

            _currentPlaylistId = PlaylistService.GetPlaylistId(url);
            _playCounts = PlaylistService.LoadPlayCounts(_currentPlaylistId);

            AfterPlaylistLoaded(result, playFirst: true, listTitle: listTitle);
            totalSw.Stop();
            AppLogger.Log(BuildPlaylistLoadedSummary(result.Channels.Count, listTitle, totalSw.Elapsed));
        }
        catch (InvalidM3uContentException ex) { HandleUnavailablePlaylistContent(ex, listTitle); }
        catch (Exception ex) { AppLogger.Log(BuildPlaylistDownloadErrorMessage(ex, listTitle)); }
        finally { EndPlaylistLoad(); }
    }

    private async void OnLoadFromFileClicked(object? sender, RoutedEventArgs e)
    {
        if (CannotStartPlaylistLoad()) return;
        var top = TopLevel.GetTopLevel(this)!;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title         = "Select M3U Playlist",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("M3U Playlist") { Patterns = new[] { "*.m3u", "*.m3u8" } },
                new FilePickerFileType("All Files")    { Patterns = new[] { "*.*"             } }
            }
        });

        if (files.Count == 0) return;
        if (CannotStartPlaylistLoad()) return;
        var path = files[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;

        var listTitle = Path.GetFileNameWithoutExtension(path);

        AppLogger.Log(BuildLoadingPlaylistMessage(listTitle));
        var loadId = BeginPlaylistLoad(listTitle);
        try
        {
            PlaylistService.ClearLastStream();
            var totalSw = Stopwatch.StartNew();
            var progress = new Progress<ParseProgressUpdate>(u => OnPlaylistLoadProgress(loadId, listTitle, u));
            var result = await PlaylistService.LoadFromFileAsync(path, progress);
            ClearCurrentXtreamState();
            PlaylistService.SaveSettings(string.Empty, path, activeXtreamPlaylistId: string.Empty);
            _currentPlaylistId = PlaylistService.GetPlaylistId(path);
            _playCounts = PlaylistService.LoadPlayCounts(_currentPlaylistId);

            AfterPlaylistLoaded(result, playFirst: true, listTitle: listTitle);
            totalSw.Stop();
            AppLogger.Log(BuildPlaylistLoadedSummary(result.Channels.Count, listTitle, totalSw.Elapsed));
        }
        catch (InvalidM3uContentException ex) { HandleUnavailablePlaylistContent(ex, listTitle); }
        catch (Exception ex) { AppLogger.LogException("LoadFromFile", ex); }
        finally { EndPlaylistLoad(); }
    }

    private void AfterPlaylistLoaded(ParseResult result, bool playFirst, string? listTitle = null, bool showSidePanel = true)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { AfterPlaylistLoaded(result, playFirst, listTitle, showSidePanel); }
                catch (Exception ex) { AppLogger.LogException("AfterPlaylistLoaded", ex); }
            });
            return;
        }
        _currentListTitle   = string.IsNullOrEmpty(listTitle) ? Program.AppDisplayName : $"{Program.AppDisplayName} - {listTitle}";
        _currentChannel = null;
        _currentChannelName = string.Empty;

        // On startup (playFirst=false) the last URL is already playing but the
        // channel name was never restored — find it in the freshly loaded list.
        if (!playFirst && !string.IsNullOrEmpty(_currentUrl))
        {
            var match = result.Channels.FirstOrDefault(c =>
                string.Equals(c.Url, _currentUrl, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                _currentChannel = match;
                _currentChannelName = match.Name;
                PlaylistService.SaveLastChannelName(match.Name);
                PlaylistService.SaveLastChannelLogoUrl(match.LogoUrl ?? string.Empty);
            }
        }

        UpdateTitle();
        SidePanel.LoadChannels(result, _playCounts);
        SidePanel.TrySelectGroup(PlaylistService.LoadLastGroup());
        _startupAutoOpenedSidePanel = !playFirst && showSidePanel;
        if (showSidePanel)
            OpenSidePanel();
        if (playFirst && result.Channels.Count > 0)
        {
            AppLogger.Log(T($"Auto-playing first channel: {result.Channels[0].Name}",
                            $"Reproduciendo automaticamente el primer canal: {result.Channels[0].Name}"));
            _currentChannel = result.Channels[0];
            _currentChannelName = result.Channels[0].Name;
            PlayChannelUrl(result.Channels[0].Url);
        }
    }

    private async Task<bool> LoadXtreamPlaylistAsync(XtreamPlaylistEntry entry, bool playFirst, bool showSidePanel, bool preservePlayback = false)
    {
        var listTitle = entry.Name;
        AppLogger.Log(BuildXtreamAuthenticatingMessage(listTitle));
        var loadId = BeginPlaylistLoad(listTitle, preservePlayback);
        try
        {
            if (!preservePlayback)
                PlaylistService.ClearLastStream();
            var totalSw = Stopwatch.StartNew();
            var progress = new Progress<ParseProgressUpdate>(u => OnPlaylistLoadProgress(loadId, listTitle, u));
            var loadResult = await XtreamClient.LoadAsync(entry, progress);

            _currentXtreamPlaylistEntryId = entry.Id;
            _currentXtreamInfo = loadResult.ConnectionInfo;
            _currentPlaylistId = loadResult.PlaylistId;
            _playCounts = PlaylistService.LoadPlayCounts(_currentPlaylistId);
            var updatedEntry = PlaylistService.SaveXtreamLastSuccessfulHost(entry.Id, loadResult.ActiveHost);
            if (updatedEntry is not null)
                _currentXtreamPlaylistEntryId = updatedEntry.Id;

            PlaylistService.SaveSettings(string.Empty, string.Empty, activeXtreamPlaylistId: entry.Id);
            var connectedMessage = BuildXtreamConnectedMessage(loadResult.ConnectionInfo);
            AppLogger.Log(connectedMessage);
            ShowCenteredMessage(connectedMessage, durationSeconds: 5);

            AfterPlaylistLoaded(loadResult.Result, playFirst, listTitle, showSidePanel);
            totalSw.Stop();
            AppLogger.Log(BuildXtreamLoadedSummary(loadResult.ConnectionInfo, loadResult.Result.Channels.Count, totalSw.Elapsed));
            return true;
        }
        catch (XtreamAuthenticationException ex)
        {
            var message = BuildXtreamAuthFailedMessage(ex.Username);
            AppLogger.Log(message);
            ShowCenteredMessage(message);
            return false;
        }
        catch (XtreamPlaylistLoadException ex)
        {
            var message = BuildXtreamChannelListErrorMessage(ex);
            AppLogger.Log(message);
            ShowCenteredMessage(message);
            return false;
        }
        catch (InvalidM3uContentException ex)
        {
            HandleUnavailablePlaylistContent(ex, listTitle);
            return false;
        }
        catch (Exception ex)
        {
            var message = BuildXtreamConnectionErrorMessage(ex, listTitle);
            AppLogger.Log(message);
            ShowCenteredMessage(message);
            return false;
        }
        finally
        {
            EndPlaylistLoad();
        }
    }

    private void ClearCurrentXtreamState()
    {
        _currentXtreamInfo = null;
        _currentXtreamPlaylistEntryId = string.Empty;
    }

    /// <summary>Resolves a human-readable name for a playlist URL from history or fixed list.</summary>
    private static string ResolveUrlListName(string url)
    {
        var fix = PlaylistService.FixedPlaylists
            .FirstOrDefault(f => string.Equals(f.Url, url, StringComparison.OrdinalIgnoreCase));
        if (fix is not null) return fix.Name;
        return PlaylistService.LoadUrlHistory()
            .FirstOrDefault(e => string.Equals(e.Url, url, StringComparison.OrdinalIgnoreCase))?.Name
            ?? (Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url);
    }

    // ── Side panel ────────────────────────────────────────────────────────────
    private void OnSidePanelPopupOpened(object? sender, EventArgs e)
    {
        // Avalonia unconditionally creates Popup HWNDs with WS_EX_TOPMOST, making
        // them float above every other application.  Remove that flag immediately
        // after the native window is created so the panel stays above our own
        // video surface (because it's a separate HWND) but not above other apps.
        try
        {
            var hwnd = TopLevel.GetTopLevel(SidePanel)?.TryGetPlatformHandle()?.Handle;
            if (hwnd.HasValue && hwnd.Value != IntPtr.Zero)
                NativeMethods.SetWindowPos(hwnd.Value, NativeMethods.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        catch (Exception ex) { AppLogger.LogException("SidePanelPopup.Opened", ex); }
    }

    private void OnRecIndicatorPopupOpened(object? sender, EventArgs e)
    {
        // Same fix: strip WS_EX_TOPMOST so the REC overlay does not float above
        // other applications when Always-on-Top is not enabled.
        try
        {
            var hwnd = TopLevel.GetTopLevel(RecDot)?.TryGetPlatformHandle()?.Handle;
            if (hwnd.HasValue && hwnd.Value != IntPtr.Zero)
                NativeMethods.SetWindowPos(hwnd.Value, NativeMethods.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        catch (Exception ex) { AppLogger.LogException("RecIndicatorPopup.Opened", ex); }
    }

    private void OnNowPlayingPopupOpened(object? sender, EventArgs e)
    {
        // Same fix for now-playing overlay: keep it above our player surface,
        // but never above unrelated apps unless the main window itself is topmost.
        try
        {
            var hwnd = TopLevel.GetTopLevel(NowPlayingText)?.TryGetPlatformHandle()?.Handle;
            if (hwnd.HasValue && hwnd.Value != IntPtr.Zero)
                NativeMethods.SetWindowPos(hwnd.Value, NativeMethods.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        catch (Exception ex) { AppLogger.LogException("NowPlayingPopup.Opened", ex); }
    }

    private void OnMuteIndicatorPopupOpened(object? sender, EventArgs e)
    {
        try
        {
            var hwnd = TopLevel.GetTopLevel(MuteIndicatorText)?.TryGetPlatformHandle()?.Handle;
            if (hwnd.HasValue && hwnd.Value != IntPtr.Zero)
                NativeMethods.SetWindowPos(hwnd.Value, NativeMethods.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        catch (Exception ex) { AppLogger.LogException("MuteIndicatorPopup.Opened", ex); }
    }

    private void OnStreamInfoPopupOpened(object? sender, EventArgs e)
    {
        // Same fix for stream-info overlay so it does not float above other apps.
        try
        {
            var hwnd = TopLevel.GetTopLevel(StreamInfoText)?.TryGetPlatformHandle()?.Handle;
            if (hwnd.HasValue && hwnd.Value != IntPtr.Zero)
                NativeMethods.SetWindowPos(hwnd.Value, NativeMethods.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        catch (Exception ex) { AppLogger.LogException("StreamInfoPopup.Opened", ex); }
    }

    private void OnCenteredMessagePopupOpened(object? sender, EventArgs e)
    {
        try
        {
            var hwnd = TopLevel.GetTopLevel(CenteredMessageText)?.TryGetPlatformHandle()?.Handle;
            if (hwnd.HasValue && hwnd.Value != IntPtr.Zero)
                NativeMethods.SetWindowPos(hwnd.Value, NativeMethods.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }
        catch (Exception ex) { AppLogger.LogException("CenteredMessagePopup.Opened", ex); }
    }
    private void OnVideoSingleTapped()
    {
        // Close the panel on a click outside it; don't reopen it.
        if (SidePanelPopup.IsOpen) CloseSidePanel();
    }

    private void ToggleSidePanel()
    {
        if (SidePanelPopup.IsOpen) CloseSidePanel();
        else                       OpenSidePanel();
    }

    private void OpenSidePanel()
    {
        if (VideoGrid.Bounds.Height > 0)
            SidePanel.Height = VideoGrid.Bounds.Height;
        SidePanelPopup.Open();
        SidePanel.FocusSearch();
    }

    private void CloseSidePanel() => SidePanelPopup.Close();

    // ── Fullscreen toggle ─────────────────────────────────────────────────────

    private void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = WindowState.Normal;
            ControlsBar.IsVisible = true;
            StatusBar.IsVisible   = true;
        }
        else
        {
            WindowState = WindowState.FullScreen;
            ControlsBar.IsVisible = false;
            StatusBar.IsVisible   = false;
        }
    }

    // ── Keyboard ──────────────────────────────────────────────────────────────

    // Called by the WH_KEYBOARD_LL hook in VideoView when VLC HWNDs have focus.
    private bool OnVideoKeyPressed(uint vkCode)
    {
        if (IsSidebarKeyboardContext())
        {
            if (vkCode != 0x1B) return false;
        }
        else if (!CanHandlePlayerShortcuts() || vkCode is not
            (0x09 or 0x1B or 0x46 or 0x50 or 0x55 or 0x4C or 0x52 or 0x6B or 0x6D
             or 0x26 or 0x28 or 0x4D or 0x48 or 0x51 or 0x41 or 0x53 or 0x54
             or 0x49 or 0x25 or 0x27))
        {
            return false;
        }

        Dispatcher.UIThread.Post(() =>
        {
            try { HandleVideoKeyPressed(vkCode); }
            catch (Exception ex) { AppLogger.LogException("VideoKeyPressed", ex); }
        });
        return true;
    }

    private void HandleVideoKeyPressed(uint vkCode)
    {
        if (IsSidebarKeyboardContext())
        {
            if (vkCode == 0x1B) // VK_ESCAPE
                CloseSidePanel();
            return;
        }

        if (!CanHandlePlayerShortcuts())
            return;

        bool panelOpen = SidePanelPopup.IsOpen;
        switch (vkCode)
        {
            case 0x09: // VK_TAB
                ToggleSidePanel();
                break;
            case 0x1B: // VK_ESCAPE
                if (panelOpen) CloseSidePanel();
                else if (WindowState == WindowState.FullScreen) ToggleFullScreen();
                break;
            case 0x46: // VK_F
                ToggleFullScreen();
                break;
            case 0x50: // VK_P
                OnPlayClicked(null, null!);
                break;
            case 0x55: // VK_U
                OnLoadFromUrlClicked(null, null!);
                break;
            case 0x4C: // VK_L
                OnLoadFromFileClicked(null, null!);
                break;
            case 0x52: // VK_R
                OnRecClicked(null, null!);
                break;
            case 0x6B: // VK_ADD (numpad +)
                AdjustVolume(5);
                break;
            case 0x6D: // VK_SUBTRACT (numpad -)
                AdjustVolume(-5);
                break;
            case 0x26: // VK_UP
                AdjustVolume(5);
                break;
            case 0x28: // VK_DOWN
                AdjustVolume(-5);
                break;
            case 0x4D: // VK_M
                ToggleMute();
                break;
            case 0x48: // VK_H
                ToggleHelp();
                break;
            case 0x51: // VK_Q
                if (IsQuitConfirmationVisible() || CanUsePlayerOnlyHotkeys()) RequestQuitConfirmation();
                else CancelQuitConfirmation();
                break;
            case 0x41: // VK_A — aspect ratio
                NextAspectRatio();
                break;
            case 0x53: // VK_S — audio track
                NextAudioTrack();
                break;
            case 0x54: // VK_T — subtitle track
                NextSubtitleTrack();
                break;
            case 0x49: // VK_I — stream info
                ToggleStreamInfo();
                break;
            case 0x25: // VK_LEFT — seek back 5 s (VOD)
                AccumulateSeek(-5_000);
                break;
            case 0x27: // VK_RIGHT — seek forward 5 s (VOD)
                AccumulateSeek(5_000);
                break;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsSidebarKeyboardContext())
        {
            if (e.Key == Key.Escape)
            {
                CloseSidePanel();
                e.Handled = true;
            }
            return;
        }

        if (!CanHandlePlayerShortcuts())
            return;

        switch (e.Key)
        {
            case Key.Tab:
                ToggleSidePanel();
                e.Handled = true;
                break;
            case Key.Escape:
                if (WindowState == WindowState.FullScreen) { ToggleFullScreen(); e.Handled = true; }
                break;
            case Key.F:
                ToggleFullScreen(); e.Handled = true;
                break;
            case Key.P:
                OnPlayClicked(null, null!); e.Handled = true;
                break;
            case Key.U:
                OnLoadFromUrlClicked(null, null!); e.Handled = true;
                break;
            case Key.L:
                OnLoadFromFileClicked(null, null!); e.Handled = true;
                break;
            case Key.R:
                OnRecClicked(null, null!); e.Handled = true;
                break;
            case Key.Add:
                AdjustVolume(5); e.Handled = true;
                break;
            case Key.Subtract:
                AdjustVolume(-5); e.Handled = true;
                break;
            case Key.Up:
                AdjustVolume(5); e.Handled = true;
                break;
            case Key.Down:
                AdjustVolume(-5); e.Handled = true;
                break;
            case Key.M:
                ToggleMute(); e.Handled = true;
                break;
            case Key.H:
                ToggleHelp(); e.Handled = true;
                break;
            case Key.Q:
                if (IsQuitConfirmationVisible() || CanUsePlayerOnlyHotkeys()) { RequestQuitConfirmation(); e.Handled = true; }
                else CancelQuitConfirmation();
                break;
            case Key.A:
                NextAspectRatio(); e.Handled = true;
                break;
            case Key.S:
                NextAudioTrack(); e.Handled = true;
                break;
            case Key.T:
                NextSubtitleTrack(); e.Handled = true;
                break;
            case Key.Left:
                AccumulateSeek(-5_000); e.Handled = true;
                break;
            case Key.Right:
                AccumulateSeek(5_000); e.Handled = true;
                break;
            case Key.I:
                ToggleStreamInfo();
                e.Handled = true;
                break;
        }
    }

    private bool CanHandlePlayerShortcuts()
    {
        if (HasBlockingOptionContext())
            return false;

        if (VideoHost.WantsVideoHotkeys)
            return true;

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        return focused is null || !IsHotkeyBlockedControl(focused);
    }

    private bool CanUsePlayerOnlyHotkeys() => CanHandlePlayerShortcuts();

    private bool IsSidebarKeyboardContext() => SidePanelPopup.IsOpen;

    private bool HasBlockingOptionContext()
    {
        if (_helpDialog is { IsVisible: true })
            return true;

        foreach (var owned in OwnedWindows)
        {
            if (owned.IsVisible)
                return true;
        }

        return false;
    }

    private void OnAnyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsPointerInsideLanguageButton(e.Source))
            return;
        CancelQuitConfirmation();
    }

    private static bool IsHotkeyBlockedControl(IInputElement focused)
        => focused is TextBox
        || focused is ComboBox
        || focused is ListBox
        || focused is ListBoxItem
        || focused is Slider;

    // ── Volume ──────────────────────────────────────────────────────────────

    private void AdjustVolume(int delta)
    {
        if (_mediaPlayer is null) return;
        _volume = Math.Clamp(_volume + delta, 0, 200);
        _mediaPlayer.Volume = _volume;
        AppLogger.Log(T($"Volume: {_volume}%", $"Volumen: {_volume}%"));
        ShowVolumeOverlay($"🔊 {_volume}%");
    }

    private void ToggleMute()
    {
        if (_mediaPlayer is null) return;
        _isMuted = !_isMuted;
        _mediaPlayer.Mute = _isMuted;
        AppLogger.Log(_isMuted ? T("Muted", "Silenciado") : T("Unmuted", "Con sonido"));
        if (_isMuted)
        {
            CancelQuitConfirmation();
            MuteIndicatorText.Text = T("🔇 Muted", "🔇 Silenciado");
            MuteIndicatorPopup.Open();
        }
        else
        {
            MuteIndicatorPopup.Close();
            ShowVolumeOverlay($"🔊 {_volume}%");
        }
    }

    private void ShowVolumeOverlay(string text, double durationSeconds = 2)
    {
        if (_quitConfirmPending && !string.Equals(text, BuildQuitConfirmationMessage(), StringComparison.Ordinal))
            CancelQuitConfirmation();

        VolumeOverlayText.Text = text;
        if (!VolumeOverlayPopup.IsOpen)
            VolumeOverlayPopup.Open();

        // Restart the auto-hide timer so rapid changes extend the visibility window.
        _volumeOverlayTimer?.Stop();
        _volumeOverlayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(durationSeconds) };
        _volumeOverlayTimer.Tick += (_, _) =>
        {
            _volumeOverlayTimer!.Stop();
            _volumeOverlayTimer = null;
            VolumeOverlayPopup.Close();
        };
        _volumeOverlayTimer.Start();
    }

    private void ShowCenteredMessage(string text, double durationSeconds = 8)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowCenteredMessage(text, durationSeconds));
            return;
        }

        CenteredMessageText.Text = text;
        if (!CenteredMessagePopup.IsOpen)
            CenteredMessagePopup.Open();

        _centeredMessageTimer?.Stop();
        _centeredMessageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(durationSeconds) };
        _centeredMessageTimer.Tick += (_, _) =>
        {
            _centeredMessageTimer!.Stop();
            _centeredMessageTimer = null;
            CenteredMessagePopup.Close();
        };
        _centeredMessageTimer.Start();
    }

    private async void ShowNowPlayingOverlay()
    {
        var channelName = string.IsNullOrWhiteSpace(_currentChannelName) ? UrlForDisplay(_currentUrl) : _currentChannelName;
        if (string.IsNullOrWhiteSpace(channelName)) return;

        var requestId = ++_nowPlayingRequestId;
        NowPlayingText.Text = channelName;
        NowPlayingLogo.Source = null;
        NowPlayingLogo.IsVisible = false;
        NowPlayingLogoFallback.IsVisible = true;

        if (!NowPlayingPopup.IsOpen)
            NowPlayingPopup.Open();

        _nowPlayingTimer?.Stop();
        _nowPlayingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _nowPlayingTimer.Tick += (_, _) =>
        {
            _nowPlayingTimer!.Stop();
            _nowPlayingTimer = null;
            NowPlayingPopup.Close();
        };
        _nowPlayingTimer.Start();

        var logoUrl = _currentChannel?.LogoUrl;
        if (string.IsNullOrWhiteSpace(logoUrl)) return;

        var logo = await ChannelVm.LoadLogoImageAsync(logoUrl);
        if (requestId == _nowPlayingRequestId && _currentChannel?.LogoUrl == logoUrl)
        {
            NowPlayingLogo.Source = logo;
            NowPlayingLogo.IsVisible = logo is not null;
            NowPlayingLogoFallback.IsVisible = logo is null;
        }
    }

    /// <summary>Logs msg to the status bar and, when fullscreen, also shows it in the overlay popup.</summary>
    private void ShowActionFeedback(string msg, double durationSeconds = 2)
    {
        AppLogger.Log(msg);
        ShowVolumeOverlay(msg, durationSeconds);
    }

    private void HandleUnavailablePlaylistContent(InvalidM3uContentException ex, string? target)
    {
        _pendingFavouriteChannel = null;
        _mediaPlayer?.Stop();

        var targetLabel = string.IsNullOrWhiteSpace(target) ? "content" : target;
        AppLogger.Log($"Playlist unavailable ({targetLabel}): {ex.Reason}");
        ShowCenteredMessage("Playlist not available at this moment. Tebas? Try again later...", durationSeconds: 8);
    }

    private static async Task<byte[]> ReadProbeBytesAsync(Stream stream, int maxBytes)
    {
        var buffer = new byte[maxBytes];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead));
            if (read <= 0)
                break;

            totalRead += read;
            if (totalRead >= InvalidM3uContent.MinimumLength)
                break;
        }

        if (totalRead == buffer.Length)
            return buffer;

        var result = new byte[totalRead];
        Array.Copy(buffer, result, totalRead);
        return result;
    }

    private static bool IsTextLikeMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
            return false;

        return mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("html", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ValidateChannelContentAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return;

        if (!uri.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return;

        using var response = await HlsProbeHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var shouldProbeText = IsLikelyHlsUrl(url) || IsTextLikeMediaType(mediaType);
        if (!shouldProbeText)
            return;

        using var stream = await response.Content.ReadAsStreamAsync();
        var sample = await ReadProbeBytesAsync(stream, 4096);
        InvalidM3uContent.EnsureValid(sample, url);
    }

    private static async Task<string> ResolvePlayableChannelUrlAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.Scheme.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return url;

        using var response = await HlsProbeHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();

        var resolvedUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var shouldProbeText = IsLikelyHlsUrl(resolvedUrl) || IsTextLikeMediaType(mediaType);

        if (shouldProbeText)
        {
            using var stream = await response.Content.ReadAsStreamAsync();
            var sample = await ReadProbeBytesAsync(stream, 4096);
            InvalidM3uContent.EnsureValid(sample, resolvedUrl);
        }

        return resolvedUrl;
    }

    private void RequestQuitConfirmation()
    {
        if (IsQuitConfirmationVisible())
        {
            CancelQuitConfirmation();
            Close();
            return;
        }

        ArmQuitConfirmation();
    }

    private void ArmQuitConfirmation()
    {
        _quitConfirmPending = true;
        _quitConfirmDeadlineUtc = DateTime.UtcNow.AddSeconds(5);
        RefreshStatusText();
        ShowVolumeOverlay(BuildQuitConfirmationMessage(), durationSeconds: 5);

        _quitConfirmTimer?.Stop();
        _quitConfirmTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _quitConfirmTimer.Tick += (_, _) =>
        {
            CancelQuitConfirmation();
        };
        _quitConfirmTimer.Start();
    }

    private void CancelQuitConfirmation()
    {
        if (!_quitConfirmPending && _quitConfirmTimer is null)
            return;

        _quitConfirmTimer?.Stop();
        _quitConfirmTimer = null;
        _quitConfirmPending = false;
        _quitConfirmDeadlineUtc = DateTime.MinValue;
        if (string.Equals(VolumeOverlayText.Text, BuildQuitConfirmationMessage(), StringComparison.Ordinal))
        {
            _volumeOverlayTimer?.Stop();
            _volumeOverlayTimer = null;
            VolumeOverlayPopup.Close();
        }
        RefreshStatusText();
    }

    private bool IsQuitConfirmationActive()
        => _quitConfirmPending && _quitConfirmTimer is not null && DateTime.UtcNow < _quitConfirmDeadlineUtc;

    private bool IsQuitConfirmationVisible()
    {
        if (!IsQuitConfirmationActive())
            return false;

        var message = BuildQuitConfirmationMessage();
        if (StatusBar.IsVisible)
            return string.Equals(StatusText.Text, message, StringComparison.Ordinal);

        return VolumeOverlayPopup.IsOpen
            && string.Equals(VolumeOverlayText.Text, message, StringComparison.Ordinal);
    }

    private string BuildQuitConfirmationMessage()
        => T("Press Q again to quit", "Pulsa Q otra vez para salir");

    private bool IsPointerInsideLanguageButton(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (ReferenceEquals(visual, LangButton))
                return true;
        }
        return false;
    }

    private void ToggleStreamInfo()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ToggleStreamInfo);
            return;
        }

        var now = DateTime.UtcNow;
        if (now - _lastStreamInfoToggleUtc < TimeSpan.FromMilliseconds(300))
            return;

        _lastStreamInfoToggleUtc = now;

        if (StreamInfoPopup.IsOpen)
            StopStreamInfo();
        else
            ShowStreamInfo();
    }

    private void ShowStreamInfo()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ShowStreamInfo);
            return;
        }

        var sb = new System.Text.StringBuilder();

        if (!string.IsNullOrEmpty(_currentChannelName))
            sb.AppendLine($"Channel : {_currentChannelName}");
        var playlistName = GetCurrentPlaylistNameForInfo();
        if (!string.IsNullOrEmpty(playlistName))
            sb.AppendLine($"List    : {playlistName}");
        if (!string.IsNullOrEmpty(_currentUrl))
        {
            sb.AppendLine($"URL     : {_currentUrl}");
        }
        if (!string.Equals(_currentChannel?.ContentKind, "live", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(_currentChannel?.ContentKind))
        {
            sb.AppendLine($"Type    : {_currentChannel.ContentKind.ToUpperInvariant()}");
        }

        if (_currentXtreamInfo is not null)
        {
            sb.AppendLine();
            sb.AppendLine("Xtream");
            sb.AppendLine($"Host    : {_currentXtreamInfo.Host}");
            sb.AppendLine($"User    : {_currentXtreamInfo.Username}");
            sb.AppendLine($"Status  : {_currentXtreamInfo.Status}");
            if (_currentXtreamInfo.IsCached)
                sb.AppendLine("Source  : Cache");
            if (_currentXtreamInfo.CreatedAt is not null)
                sb.AppendLine($"Created : {_currentXtreamInfo.CreatedAt.Value.LocalDateTime:yyyy-MM-dd HH:mm}");
            if (_currentXtreamInfo.ExpiryDate is not null)
                sb.AppendLine($"Expires : {_currentXtreamInfo.ExpiryDate.Value.LocalDateTime:yyyy-MM-dd HH:mm}");
            if (_currentXtreamInfo.ActiveConnections is not null || _currentXtreamInfo.MaxConnections is not null)
                sb.AppendLine($"Conn    : {_currentXtreamInfo.ActiveConnections?.ToString() ?? "?"}/{_currentXtreamInfo.MaxConnections?.ToString() ?? "?"}");
            if (_currentXtreamInfo.AllowedOutputFormats.Count > 0)
                sb.AppendLine($"Formats : {string.Join(", ", _currentXtreamInfo.AllowedOutputFormats)}");
            if (!string.IsNullOrWhiteSpace(_currentXtreamInfo.Protocol))
                sb.AppendLine($"Proto   : {_currentXtreamInfo.Protocol}");
        }

        bool hasVideoTrack = false;
        if (_media is not null)
        {
            foreach (var track in _media.Tracks)
            {
                var codec = FourCcToString(track.Codec);
                if (track.TrackType == TrackType.Video)
                {
                    sb.AppendLine();
                    sb.Append($"Video   : {codec}");
                    if (track.Data.Video.Width > 0)
                        sb.Append($"  {track.Data.Video.Width}\u00d7{track.Data.Video.Height}");
                    if (track.Data.Video.FrameRateDen > 0 && track.Data.Video.FrameRateNum > 0)
                        sb.Append($"  {(double)track.Data.Video.FrameRateNum / track.Data.Video.FrameRateDen:0.##} fps");
                    if (track.Bitrate > 0)
                        sb.Append($"  {track.Bitrate / 1000} kbps");
                    sb.AppendLine();
                    hasVideoTrack = true;
                }
                else if (track.TrackType == TrackType.Audio)
                {
                    sb.Append($"Audio   : {codec}");
                    if (track.Data.Audio.Channels > 0) sb.Append($"  {track.Data.Audio.Channels}ch");
                    if (track.Data.Audio.Rate > 0)     sb.Append($"  {track.Data.Audio.Rate} Hz");
                    if (track.Bitrate > 0)             sb.Append($"  {track.Bitrate / 1000} kbps");
                    if (!string.IsNullOrEmpty(track.Language)) sb.Append($"  [{track.Language}]");
                    sb.AppendLine();
                }
            }
        }

        if (!hasVideoTrack)
        {
            var fps = _mediaPlayer?.Fps ?? 0f;
            sb.AppendLine();
            sb.Append("Video   : ");
            sb.AppendLine(fps > 0f ? $"{fps:0.##} fps" : "(info not yet available)");
        }

        sb.AppendLine();
        sb.Append($"Volume  : {_volume}%{(_isMuted ? "  [muted]" : "")}");

        StreamInfoText.Text = sb.ToString().TrimEnd();
        _streamInfoTimer?.Stop();
        StreamInfoPopup.Close();
        StreamInfoPopup.Open();
        _streamInfoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _streamInfoTimer.Tick += (_, _) => StopStreamInfo();
        _streamInfoTimer.Start();
    }

    private void StopStreamInfo()
    {
        _streamInfoTimer?.Stop();
        _streamInfoTimer = null;
        StreamInfoPopup.Close();
    }

    private static string FourCcToString(uint codec)
    {
        if (codec == 0) return "?";
        var c = new char[4];
        c[0] = (char)(codec & 0xFF);
        c[1] = (char)((codec >> 8)  & 0xFF);
        c[2] = (char)((codec >> 16) & 0xFF);
        c[3] = (char)((codec >> 24) & 0xFF);
        return new string(c).Trim('\0').ToUpperInvariant();
    }

    private void OnStreamInfoClick(object? sender, PointerPressedEventArgs e)
    {
        StopStreamInfo();
    }

    private void NextAspectRatio()
    {
        if (_mediaPlayer is null) return;
        _aspectRatioIndex = (_aspectRatioIndex + 1) % AspectRatios.Length;
        var ratio = AspectRatios[_aspectRatioIndex];
        _mediaPlayer.CropGeometry = null;
        _mediaPlayer.AspectRatio  = ratio;
        ShowActionFeedback(T("Aspect ratio: " + (ratio ?? "Default"), "Proporci\u00f3n: " + (ratio ?? "Defecto")));
    }

    private void ResetAspectRatio()
    {
        if (_mediaPlayer is null) return;
        _aspectRatioIndex = 0;
        _mediaPlayer.CropGeometry = null;
        _mediaPlayer.AspectRatio  = null;
        ShowActionFeedback(T("Aspect ratio: Default", "Proporción: Defecto"));
    }

    private void NextAudioTrack()
    {
        if (_mediaPlayer is null) return;
        var valid = _mediaPlayer.AudioTrackDescription.Where(t => t.Id != -1).ToArray();
        if (valid.Length == 0) { ShowActionFeedback(T("No audio tracks available", "Sin pistas de audio")); return; }
        int cur = _mediaPlayer.AudioTrack;
        int idx  = Array.FindIndex(valid, t => t.Id == cur);
        int next = (idx + 1) % valid.Length;
        _mediaPlayer.SetAudioTrack(valid[next].Id);
        ShowActionFeedback(T($"Audio: {valid[next].Name}", $"Audio: {valid[next].Name}"));
    }

    private void SetVolumeTo(int percent)
    {
        if (_mediaPlayer is null) return;
        _volume = Math.Clamp(percent, 0, 200);
        _mediaPlayer.Volume = _volume;
        ShowActionFeedback(T($"Volume: {_volume}%", $"Volumen: {_volume}%"));
    }

    private void NextSubtitleTrack()
    {
        if (_mediaPlayer is null) return;
        var valid = _mediaPlayer.SpuDescription.Where(t => t.Id != -1).ToArray();
        if (valid.Length == 0) { ShowActionFeedback(T("No subtitle tracks available", "Sin subtítulos")); return; }
        int cur = _mediaPlayer.Spu;
        int idx  = Array.FindIndex(valid, t => t.Id == cur);
        // If currently disabled (idx == -1), wrap to 0 (first track).
        int next = (idx + 1) % valid.Length;
        _mediaPlayer.SetSpu(valid[next].Id);
        ShowActionFeedback(T($"Subtitles: {valid[next].Name}", $"Subtítulos: {valid[next].Name}"));
    }

    private void DisableSubtitles()
    {
        if (_mediaPlayer is null) return;
        _mediaPlayer.SetSpu(-1);
        ShowActionFeedback(T("Subtitles disabled", "Subtítulos desactivados"));
    }

    // ── Context menu (right-click on video) ───────────────────────────────────

    private void ShowContextMenu(int screenX, int screenY)
    {
        const uint MF_STRING       = 0x00000000;
        const uint MF_SEPARATOR    = 0x00000800;
        const uint MF_GRAYED       = 0x00000001;
        const uint MF_POPUP        = 0x00000010;
        const uint TPM_RETURNCMD   = 0x0100;
        const uint TPM_RIGHTBUTTON = 0x0002;

        bool hasUrl    = !string.IsNullOrEmpty(_currentUrl);
        bool hasPlayer = _mediaPlayer is not null;

        IntPtr hMenu = NativeMethods.CreatePopupMenu();
        NativeMethods.AppendMenu(hMenu, MF_STRING,    new UIntPtr(1001), "Fullscreen (F)");
        NativeMethods.AppendMenu(hMenu, MF_STRING,    new UIntPtr(1002), "Channel Browser (Tab)");
        NativeMethods.AppendMenu(hMenu, MF_SEPARATOR, new UIntPtr(0),    string.Empty);
        NativeMethods.AppendMenu(hMenu, MF_STRING | (hasUrl ? 0u : MF_GRAYED), new UIntPtr(1003), "Copy Stream URL");
        NativeMethods.AppendMenu(hMenu, MF_STRING | (hasPlayer ? 0u : MF_GRAYED), new UIntPtr(1005), "Stream Info (I)");
        NativeMethods.AppendMenu(hMenu, MF_SEPARATOR, new UIntPtr(0), string.Empty);
        NativeMethods.AppendMenu(hMenu, MF_STRING, new UIntPtr(1007), "Football TV Guide");

        // ── Aspect ratio ─────────────────────────────────────────────────────
        NativeMethods.AppendMenu(hMenu, MF_SEPARATOR, new UIntPtr(0), string.Empty);
        NativeMethods.AppendMenu(hMenu, MF_STRING | (hasPlayer ? 0u : MF_GRAYED), new UIntPtr(2001), "Next Aspect Ratio (A)");
        NativeMethods.AppendMenu(hMenu, MF_STRING | (hasPlayer ? 0u : MF_GRAYED), new UIntPtr(2002), "Reset Aspect Ratio");

        // ── Audio ─────────────────────────────────────────────────────────────
        NativeMethods.AppendMenu(hMenu, MF_SEPARATOR, new UIntPtr(0), string.Empty);
        NativeMethods.AppendMenu(hMenu, MF_STRING | (hasPlayer ? 0u : MF_GRAYED), new UIntPtr(2003), "Next Audio Track (S)");

        // ── Volume submenu ────────────────────────────────────────────────────
        NativeMethods.AppendMenu(hMenu, MF_SEPARATOR, new UIntPtr(0), string.Empty);
        IntPtr hVolMenu = NativeMethods.CreatePopupMenu();
        NativeMethods.AppendMenu(hVolMenu, MF_STRING, new UIntPtr(3001), "0%");
        NativeMethods.AppendMenu(hVolMenu, MF_STRING, new UIntPtr(3002), "10%");
        NativeMethods.AppendMenu(hVolMenu, MF_STRING, new UIntPtr(3003), "25%");
        NativeMethods.AppendMenu(hVolMenu, MF_STRING, new UIntPtr(3004), "50%");
        NativeMethods.AppendMenu(hVolMenu, MF_STRING, new UIntPtr(3005), "75%");
        NativeMethods.AppendMenu(hVolMenu, MF_STRING, new UIntPtr(3006), "100%");
        NativeMethods.AppendMenu(hVolMenu, MF_STRING, new UIntPtr(3007), "150%");
        NativeMethods.AppendMenu(hVolMenu, MF_STRING, new UIntPtr(3008), "200%");
        NativeMethods.AppendMenu(hMenu, MF_POPUP, (UIntPtr)(ulong)hVolMenu.ToInt64(), "Set Volume");
        NativeMethods.AppendMenu(hMenu, MF_STRING, new UIntPtr(2004), _isMuted ? "Unmute Audio (M)" : "Mute Audio (M)");

        // ── Subtitles ─────────────────────────────────────────────────────────
        NativeMethods.AppendMenu(hMenu, MF_SEPARATOR, new UIntPtr(0), string.Empty);
        NativeMethods.AppendMenu(hMenu, MF_STRING | (hasPlayer ? 0u : MF_GRAYED), new UIntPtr(2005), "Next Subtitles Track (T)");
        NativeMethods.AppendMenu(hMenu, MF_STRING | (hasPlayer ? 0u : MF_GRAYED), new UIntPtr(2006), "Disable Subtitles");

        IntPtr hwnd = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        // VLC may have hidden the cursor over the video surface — restore it
        // before the menu appears so it doesn't stay invisible during interaction.
        NativeMethods.SetCursor(NativeMethods.LoadCursor(IntPtr.Zero, NativeMethods.IDC_ARROW));
        VideoHost.SuppressMouseHook = true;
        uint cmd = NativeMethods.TrackPopupMenu(
            hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, screenX, screenY, 0, hwnd, IntPtr.Zero);
        VideoHost.SuppressMouseHook = false;
        NativeMethods.DestroyMenu(hMenu); // recursively destroys hVolMenu too

        if      (cmd == 1001) ToggleFullScreen();
        else if (cmd == 1002) ToggleSidePanel();
        else if (cmd == 1003 && hasUrl)
        {
            _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(_currentUrl);
            AppLogger.Log(T("Stream URL copied to clipboard.", "URL del stream copiada al portapapeles."));
        }
        else if (cmd == 1005) ShowStreamInfo();
        else if (cmd == 1007) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://liveonsat.com/2day.php") { UseShellExecute = true });
        else if (cmd == 1004) ToggleHelp();
        else if (cmd == 2001) NextAspectRatio();
        else if (cmd == 2002) ResetAspectRatio();
        else if (cmd == 2003) NextAudioTrack();
        else if (cmd >= 3001 && cmd <= 3008)
        {
            int[] vols = { 0, 10, 25, 50, 75, 100, 150, 200 };
            SetVolumeTo(vols[cmd - 3001]);
        }
        else if (cmd == 2004) ToggleMute();
        else if (cmd == 2005) NextSubtitleTrack();
        else if (cmd == 2006) DisableSubtitles();
    }

    // ── Cleanup ───────────────────────────────────────────────────────────────

    private async Task ConfirmCloseWithRecordingAsync()
    {
        string msg;
        if (_isRecording && _recScheduleTimer is not null)
            msg = T(
                "A recording is in progress and another is scheduled.\n\nExiting will stop the current recording (the file may be incomplete) and cancel the scheduled one.\n\nExit anyway?",
                "Hay una grabaci\u00f3n en curso y otra programada.\n\nSalir detendr\u00e1 la grabaci\u00f3n actual (el archivo puede quedar incompleto) y cancelar\u00e1 la programada.\n\n\u00bfSalir de todas formas?");
        else if (_isRecording)
            msg = T(
                "Recording in progress. Exiting will stop the recording and the file may be incomplete.\n\nExit anyway?",
                "Grabaci\u00f3n en curso. Salir detendr\u00e1 la grabaci\u00f3n y el archivo puede quedar incompleto.\n\n\u00bfSalir de todas formas?");
        else
            msg = T(
                "A recording is scheduled. Exiting will cancel it.\n\nExit anyway?",
                "Hay una grabaci\u00f3n programada. Salir la cancelar\u00e1.\n\n\u00bfSalir de todas formas?");

        bool confirmed = false;
        var dlg = new Window
        {
            Title                 = T("Exit", "Salir"),
            Width                 = 400,
            SizeToContent         = SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Padding               = new Thickness(16, 14),
        };
        var yesBtn = new Button { Content = T("Exit", "Salir"),      HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 4, 0) };
        var noBtn  = new Button { Content = T("Cancel", "Cancelar"), HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(4, 0, 0, 0) };
        yesBtn.Click += (_, _) => { confirmed = true; dlg.Close(); };
        noBtn.Click  += (_, _) => dlg.Close();
        var btnRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new Thickness(0, 14, 0, 0) };
        Grid.SetColumn(yesBtn, 0);
        Grid.SetColumn(noBtn,  1);
        btnRow.Children.Add(yesBtn);
        btnRow.Children.Add(noBtn);
        var root = new StackPanel();
        root.Children.Add(new TextBlock
        {
            Text         = msg,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        });
        root.Children.Add(btnRow);
        dlg.Content = root;
        await dlg.ShowDialog(this);
        if (!confirmed) return;
        _confirmingClose = true;
        Close();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_confirmingClose && (_isRecording || _recScheduleTimer is not null))
        {
            e.Cancel = true;
            _ = ConfirmCloseWithRecordingAsync();
            return;
        }

        if (_mediaPlayer is not null)
        {
            _mediaPlayer.EndReached      -= OnEndReached;
            _mediaPlayer.EncounteredError -= OnPlaybackError;
            _mediaPlayer.Buffering        -= OnBuffering;
            _mediaPlayer.Playing          -= OnVlcPlaying;
            _mediaPlayer.Stopped          -= OnVlcStopped;
            _mediaPlayer.Paused           -= OnVlcPaused;
            _mediaPlayer.LengthChanged    -= OnVlcLengthChanged;
            _positionTimer?.Stop();
            _seekCommitTimer?.Stop();
            _mediaPlayer.Stop();
            _mediaPlayer.Dispose();
        }
        _media?.Dispose();
        _libVlc?.Dispose();
    }
}
