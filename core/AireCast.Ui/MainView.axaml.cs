// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AireCast.Core.Discovery;
using AireCast.Core.Mirror;
using AireCast.Core.Pairing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AireCast.Core.Localization;

namespace AireCast.Ui;

/// <summary>Una fila de la lista de dispositivos.</summary>
public sealed record DeviceRow(AirPlayDevice Device, bool Paired)
{
    public string Name => Device.Name.Replace(' ', ' ');
    public string Details => HasState ? $"{Device.Model} · {State}" : Device.Model;
    public string State => !Device.SupportsVideo ? Texts.Get("device.audioOnly")
        : Device.NeedsPairing ? Texts.Get(Paired ? "device.paired" : "device.pin")
        : Device.NeedsPassword ? Texts.Get("ui.password") : "";
    public bool HasState => State.Length > 0;
    public bool Ready => Device.SupportsVideo && (!Device.NeedsPairing || Paired);
}

/// <summary>La pantalla de AireCast: la misma en el escritorio y en Android.</summary>
public partial class MainView : UserControl
{
    private const int CodeLength = 4;
    private const int PasswordMaxLength = 64;
    private static readonly TimeSpan ScanTime = TimeSpan.FromSeconds(5);
    // Por instancia: los nombres dependen del idioma, que se elige al arrancar.
    private readonly Dictionary<string, string> ResolutionNames = new()
    {
        ["720p"] = "720p",
        ["1080p"] = "1080p",
        ["1440p"] = "1440p",
        ["2160p"] = "4K",
        ["native"] = Texts.Get("res.native"),
    };

    private readonly Dictionary<string, string> NetworkNames = new()
    {
        ["normal"] = Texts.Get("net.good"),
        ["unstable"] = Texts.Get("net.unstable"),
    };

    private static string UnstableNetworkHint => Texts.Format("hint.unstableNetwork", NetworkProfile.UnstableAudioMarginMs);
    private static string LegacyNetworkHint => Texts.Get("hint.legacyNetwork");
    private static string AllResolutionsHint => Texts.Get("hint.allResolutions");
    private static string LegacyResolutionsHint => Texts.Get("hint.legacyResolutions");
    private static string ScaledResolutionsHint => Texts.Get("hint.scaledResolutions");

    private readonly IMirrorPlatform _platform = App.Platform;
    private readonly CancellationTokenSource _closing = new();
    private TopLevel? _topLevel;
    private AirPlayPairing? _pairing;
    private CancellationTokenSource? _mirror;
    private Task? _mirrorTask;
    private TaskCompletionSource<string>? _code;
    private LiveMirror? _live;
    private DeviceRow? _mirrorRow;
    private bool _canExtend;
    private bool _askingPassword;

    /// <summary>La última TV en la que se compartió, para elegirla sola al abrir.</summary>
    private string? _lastDevice;

    /// <summary>La primera búsqueda tras abrir: la única que puede compartir sola.</summary>
    private bool _firstScan = true;
    private bool _loadingSettings;

    public MainView()
    {
        InitializeComponent();
        ShareNote.Text = _platform.ShareNote;
        ShareNote.IsVisible = _platform.ShareNote is not null;
        LoadSettings();
        Loaded += async (_, _) => await ScanAsync();
        Loaded += async (_, _) => await RefreshExtendAsync();
        // Android da el área segura antes de conocer la escala de la pantalla, y no avisa cuando la corrige.
        SizeChanged += (_, _) => UpdateSafeArea();
    }

    private DeviceRow? Selected => DeviceList.SelectedItem as DeviceRow;

    /// <summary>Si hay un duplicado en marcha.</summary>
    public bool Mirroring => _mirrorTask is { IsCompleted: false };

    private string ResolutionsHint => _platform.Resolutions.Contains("native") ? AllResolutionsHint : ScaledResolutionsHint;

    // --- Barras del sistema y teclado ---------------------------------------------------------

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel?.InsetsManager is { } insets)
        {
            insets.DisplayEdgeToEdgePreference = true;
            insets.SafeAreaChanged += OnSafeAreaChanged;
        }
        if (_topLevel?.InputPane is { } pane)
            pane.StateChanged += OnInputPaneChanged;
        if (_topLevel is not null)
            _topLevel.BackRequested += OnBackRequested;
        UpdateSafeArea();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_topLevel?.InsetsManager is { } insets)
            insets.SafeAreaChanged -= OnSafeAreaChanged;
        if (_topLevel?.InputPane is { } pane)
            pane.StateChanged -= OnInputPaneChanged;
        if (_topLevel is not null)
            _topLevel.BackRequested -= OnBackRequested;
        _topLevel = null;
    }

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e) => UpdateSafeArea();

    private void OnInputPaneChanged(object? sender, InputPaneStateEventArgs e) => UpdateSafeArea();

    /// <summary>Deja fuera las barras del sistema y el teclado en pantalla, que se dibujan encima de la app.</summary>
    private void UpdateSafeArea()
    {
        Thickness safe = _topLevel?.InsetsManager?.SafeAreaPadding ?? default;
        double keyboard = _topLevel?.InputPane is { State: InputPaneState.Open } pane ? pane.OccludedRect.Height : 0;
        Padding = new Thickness(safe.Left, safe.Top, safe.Right, Math.Max(safe.Bottom, keyboard));
    }

    // --- Pantallas -----------------------------------------------------------------------------

    private void OnOpenSettings(object? sender, RoutedEventArgs e) => SettingsPage.IsVisible = true;

    private void OnCloseSettings(object? sender, RoutedEventArgs e) => SettingsPage.IsVisible = false;

    private void OnOpenLog(object? sender, RoutedEventArgs e) => LogPage.IsVisible = true;

    private void OnCloseLog(object? sender, RoutedEventArgs e) => LogPage.IsVisible = false;

    /// <summary>
    /// El botón atrás de Android vuelve a la pantalla anterior. Con un duplicado en marcha tampoco cierra
    /// la app: la pantalla nueva no sabría de él y no quedaría botón de «Detener».
    /// </summary>
    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (CodePanel.IsVisible)
            CancelCode();
        else if (PairPanel.IsVisible)
            CancelPairing();
        else if (LogPage.IsVisible)
            LogPage.IsVisible = false;
        else if (SettingsPage.IsVisible)
            SettingsPage.IsVisible = false;
        else if (!Mirroring)
            return;
        e.Handled = true;
    }

    // --- Ajustes ------------------------------------------------------------------------------

    private void LoadSettings()
    {
        _loadingSettings = true;
        AppSettings settings = AppSettings.Load();
        ShowResolutions(_platform.Resolutions, settings.Resolution, ResolutionsHint);
        FpsBox.ItemsSource = VideoOptions.FpsChoices.ToList();
        FpsBox.SelectedItem = settings.Fps;
        NetworkBox.ItemsSource = NetworkProfile.Choices.Select(profile => NetworkNames[profile.Name]).ToList();
        NetworkBox.SelectedItem = NetworkNames[settings.Network];
        HardwareRow.IsVisible = _platform.CanChooseEncoder;
        HardwareSwitch.IsChecked = settings.Hardware;
        ShareOnOpenSwitch.IsChecked = settings.ShareOnOpen;
        _languages = [("auto", Texts.Get("ui.languageAuto")), .. Texts.Languages];
        LanguageBox.ItemsSource = _languages.Select(language => language.Name).ToList();
        LanguageBox.SelectedIndex = Math.Max(0, _languages.FindIndex(language => language.Code == settings.Language));
        _lastDevice = settings.LastDevice;
        _extendChosen = settings.Extend;
        ExtendModeButton.IsChecked = settings.Extend;
        MirrorModeButton.IsChecked = !settings.Extend;
        UpdateNetwork(null);
        _loadingSettings = false;
    }

    /// <summary>
    /// La opción de red solo cambia algo con receptores HomeKit. Con un Apple TV antiguo sigue disponible, para
    /// que la elección se guarde para las demás TVs, y la pista explica que en esta no se usa.
    /// </summary>
    private void UpdateNetwork(DeviceRow? row)
    {
        bool legacy = row is { Device.UsesHomeKit: false };
        NetworkHint.Text = legacy ? LegacyNetworkHint : UnstableNetworkHint;
    }

    private void ShowResolutions(IEnumerable<string> resolutions, string selected, string hint)
    {
        var choices = resolutions.ToList();
        ResolutionBox.ItemsSource = choices.Select(resolution => ResolutionNames[resolution]).ToList();
        ResolutionBox.SelectedItem = ResolutionNames[choices.Contains(selected) ? selected : "1080p"];
        ResolutionHint.Text = hint;
    }

    /// <summary>Solo ofrece lo que admite el receptor elegido; la elección guardada se conserva para los demás.</summary>
    private void UpdateResolutions(DeviceRow? row)
    {
        _loadingSettings = true;
        string saved = AppSettings.Load().Resolution;
        if (row is { Device.UsesHomeKit: false })
            ShowResolutions(_platform.Resolutions.Intersect(VideoOptions.LegacyResolutions), saved, LegacyResolutionsHint);
        else
            ShowResolutions(_platform.Resolutions, saved, ResolutionsHint);
        _loadingSettings = false;
    }

    private string SelectedResolution => ResolutionNames.First(entry => entry.Value == (string?)ResolutionBox.SelectedItem).Key;

    private int SelectedFps => (int)FpsBox.SelectedItem!;

    private string SelectedNetwork => NetworkNames.First(entry => entry.Value == (string?)NetworkBox.SelectedItem).Key;

    private bool UseHardware => HardwareSwitch.IsChecked != false;

    private void OnSettingChanged(object? sender, SelectionChangedEventArgs e) => SaveSettings();

    private void OnHardwareChanged(object? sender, RoutedEventArgs e) => SaveSettings();

    private void OnShareOnOpenChanged(object? sender, RoutedEventArgs e) => SaveSettings();

    /// <summary>«Automático» y los idiomas con traducción, con su nombre en ese idioma.</summary>
    private List<(string Code, string Name)> _languages = [];

    private string SelectedLanguage => LanguageBox.SelectedIndex is >= 0 and var index && index < _languages.Count ? _languages[index].Code : "auto";

    /// <summary>Se guarda y se aplica al volver a abrir: cambiar todos los textos en caliente no compensa.</summary>
    private void OnLanguageChanged(object? sender, SelectionChangedEventArgs e) => SaveSettings();

    /// <summary>
    /// El modo elegido, recordado aparte: al tocar un botón, Avalonia lo marca y avisa antes de desmarcar el
    /// otro, así que en ese momento los dos están marcados y su estado no sirve para saber cuál se eligió.
    /// </summary>
    private bool _extendChosen;

    private bool ExtendMode => _canExtend && _extendChosen;

    private bool _installing;

    /// <summary>Se eligió ampliar, pero falta instalar algo: compartir así duplicaría sin avisar.</summary>
    private bool ExtendNeedsSetup => _extendChosen && !_canExtend && _platform.ExtendSetup is not null;

    private async Task RefreshExtendAsync()
    {
        _canExtend = await _platform.CanExtendAsync();
        ModeRow.IsVisible = _canExtend || _platform.ExtendSetup is not null;
        UpdateExtendSetup();
    }

    private void UpdateExtendSetup()
    {
        ExtendSetupCard.IsVisible = ExtendNeedsSetup;
        if (_platform.ExtendSetup is { } setup)
            ExtendSetupText.Text = Mirroring ? Texts.Format("setup.stopToInstall", setup.Explanation) : setup.Explanation;
        InstallButton.IsEnabled = !_installing && !Mirroring;
        UpdateShareButton();
    }

    private void UpdateShareButton() =>
        ShareButton.IsEnabled = Selected is { Ready: true } && !Mirroring && !_installing && !ExtendNeedsSetup;

    private async void OnInstallExtend(object? sender, RoutedEventArgs e)
    {
        if (_platform.ExtendSetup is not { } setup || _installing || Mirroring)
            return;
        _installing = true;
        UpdateExtendSetup();
        SetStatus(Texts.Get("setup.installing"));
        try
        {
            await Task.Run(() => setup.InstallAsync(LogFromAnyThread, _closing.Token));
            // Windows tarda un poco en dar de alta el dispositivo.
            for (int i = 0; i < 20 && !await _platform.CanExtendAsync(); i++)
                await Task.Delay(500, _closing.Token);
            await RefreshExtendAsync();
            SetStatus(_canExtend
                ? Texts.Get("setup.installed")
                : Texts.Get("setup.restart"));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            Log(ex.Message);
            SetStatus(ex.Message);
        }
        finally
        {
            _installing = false;
            UpdateExtendSetup();
        }
    }

    private async void OnExtendTerms(object? sender, RoutedEventArgs e)
    {
        if (_platform.ExtendSetup is { } setup && _topLevel is not null)
            await _topLevel.Launcher.LaunchUriAsync(setup.Terms);
    }

    /// <summary>Cada botón de modo avisa al marcarse y al desmarcarse: basta con el que se marca.</summary>
    private async void OnModeChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true } button)
            return;
        _extendChosen = button == ExtendModeButton;
        Log(Texts.Format("log.modeChosen", Texts.Get(_extendChosen ? "log.extendMode" : "log.mirrorMode")));
        // Al cargar los ajustes todavía no se sabe si se puede ampliar: de eso se ocupa Loaded.
        if (_loadingSettings)
            return;
        // Puede que se haya instalado por fuera con la app abierta: se mira antes de aplicar el cambio.
        if (ExtendNeedsSetup)
            await RefreshExtendAsync();
        SaveSettings();
        UpdateExtendSetup();
    }

    /// <summary>La imagen elegida para esa TV. Un Apple TV antiguo se queda en 1080p como mucho.</summary>
    private VideoOptions VideoFor(DeviceRow row)
    {
        string resolution = row.Device.UsesHomeKit || VideoOptions.LegacyResolutions.Contains(SelectedResolution) ? SelectedResolution : "1080p";
        return VideoOptions.Create(resolution, SelectedFps) with { UseHardware = UseHardware, Extend = ExtendMode };
    }

    private NetworkProfile NetworkFor(DeviceRow row) => row.Device.UsesHomeKit ? NetworkProfile.Parse(SelectedNetwork) : NetworkProfile.Normal;

    private void SaveSettings()
    {
        if (_loadingSettings || ResolutionBox.SelectedItem is null || FpsBox.SelectedItem is null || NetworkBox.SelectedItem is null)
            return;
        new AppSettings(SelectedResolution, SelectedFps, SelectedNetwork, UseHardware, _extendChosen,
            ShareOnOpenSwitch.IsChecked == true, _lastDevice, SelectedLanguage).Save();
        // En plena transmisión se aplican ya: la imagen sin cortar, la red reconectando.
        if (Mirroring && _live is not null && _mirrorRow is not null)
        {
            VideoOptions video = VideoFor(_mirrorRow);
            Log(Texts.Format("log.liveSettings", video.Width, video.Height, video.Fps, Texts.Get(video.Extend ? "log.extendMode" : "log.mirrorMode")));
            _live.Update(video, NetworkFor(_mirrorRow));
        }
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private void Log(string text)
    {
        string log = (LogBox.Text ?? "") + text + "\n";
        LogBox.Text = log.Length > 100000 ? log[^50000..] : log;
        LogBox.CaretIndex = LogBox.Text.Length;
    }

    private void LogFromAnyThread(string text) => Dispatcher.UIThread.Post(() => Log(text));

    // --- Búsqueda -----------------------------------------------------------------------------

    private async void OnScan(object? sender, RoutedEventArgs e) => await ScanAsync();

    private async Task ScanAsync()
    {
        ScanButton.IsEnabled = false;
        EmptyText.Text = Texts.Get("scan.checkTv");
        SetStatus(Texts.Get("scan.searching"));
        // Al abrir, con «Compartir al abrir» o desde el acceso directo, se busca la última TV y se comparte en
        // cuanto aparece, sin esperar a que termine la búsqueda. Las demás TVs aparecen después.
        bool shareNow = _firstScan && _lastDevice is not null && (ShareOnOpenSwitch.IsChecked == true || App.ShareOnStart);
        bool stoppedEarly = false;
        try
        {
            string? selected = Selected?.Device.Id ?? (_firstScan ? _lastDevice : null);
            IReadOnlyList<AirPlayDevice> devices;
            using (_platform.BeginDiscovery())
                devices = await AirPlayBrowser.DiscoverAsync(ScanTime, _closing.Token,
                    shareNow ? device => device.Id == _lastDevice : null);
            stoppedEarly = shareNow && devices.Any(device => device.Id == _lastDevice);
            var rows = devices.Select(device => new DeviceRow(device, CredentialStore.Find(device.Identifiers) is not null)).ToList();
            DeviceList.ItemsSource = rows;
            DeviceList.SelectedItem = rows.FirstOrDefault(row => row.Device.Id == selected);
            EmptyText.Text = rows.Count == 0 ? Texts.Get("scan.none") : "";
            SetStatus(rows.Count == 1 ? Texts.Get("scan.one") : Texts.Format("scan.many", rows.Count));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            SetStatus(Texts.Format("scan.failed", ex.Message));
        }
        finally
        {
            _firstScan = false;
        }
        ScanButton.IsEnabled = true;

        if (shareNow && Selected is { Ready: true } row && row.Device.Id == _lastDevice && !Mirroring)
        {
            Log(Texts.Format("log.sharingLast", row.Name));
            OnShare(null, new RoutedEventArgs());
        }
        // La búsqueda se cortó al encontrar la TV: se completa la lista con el resto.
        if (stoppedEarly)
            await ScanAsync();
    }

    private async void OnDeviceSelected(object? sender, SelectionChangedEventArgs e)
    {
        DeviceRow? row = Selected;
        UpdateShareButton();
        UpdateResolutions(row);
        UpdateNetwork(row);
        ClosePairing();
        if (row is { Device.NeedsPairing: true, Paired: false })
            await BeginPairingAsync(row);
    }

    // --- Emparejamiento -----------------------------------------------------------------------

    private async Task BeginPairingAsync(DeviceRow row)
    {
        PairPanel.IsVisible = true;
        PairTitle.Text = Texts.Format("pin.title", row.Name);
        PinBox.Text = "";
        SetStatus(Texts.Format("pin.requesting", row.Name));
        try
        {
            _pairing = await AirPlayPairing.BeginAsync(row.Device, _closing.Token);
            SetStatus(Texts.Format("pin.enter", row.Name));
            PinBox.Focus();
        }
        catch (Exception ex) when (ex is IOException or SocketException or PairingException)
        {
            SetStatus(Texts.Format("pin.startFailed", ex.Message));
        }
    }

    private void ClosePairing()
    {
        _pairing?.Dispose();
        _pairing = null;
        PairPanel.IsVisible = false;
    }

    private async void OnPair(object? sender, RoutedEventArgs e) => await FinishPairingAsync();

    private void OnCancelPair(object? sender, RoutedEventArgs e) => CancelPairing();

    /// <summary>Sin emparejar no se puede compartir con esa TV: se deja sin elegir.</summary>
    private void CancelPairing()
    {
        ClosePairing();
        DeviceList.SelectedItem = null;
        SetStatus("");
    }

    private async void OnPinKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            await FinishPairingAsync();
    }

    private async Task FinishPairingAsync()
    {
        if (_pairing is null || Selected is not { } row)
            return;
        PinButton.IsEnabled = false;
        SetStatus(Texts.Format("pin.checking", row.Name));
        try
        {
            Credentials credentials = await _pairing.FinishAsync(PinBox.Text ?? "", _closing.Token);
            CredentialStore.Save(row.Device.Id, credentials);
            ClosePairing();
            SetStatus(Texts.Format("pin.paired", row.Name));
            await ScanAsync();
        }
        catch (Exception ex) when (ex is IOException or SocketException or PairingException)
        {
            ClosePairing();
            SetStatus(Texts.Format("pin.failed", ex.Message));
            DeviceList.SelectedItem = null;
        }
        finally
        {
            PinButton.IsEnabled = true;
        }
    }

    // --- Código en pantalla -------------------------------------------------------------------

    private Task<string> AskCodeAsync(bool retry, CancellationToken ct)
    {
        var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => code.TrySetCanceled(ct));
        _code = code;
        Dispatcher.UIThread.Post(() =>
        {
            _askingPassword = Selected is { Device.NeedsPassword: true };
            CodePanel.IsVisible = true;
            CodeBox.Text = "";
            CodeBox.MaxLength = _askingPassword ? PasswordMaxLength : CodeLength;
            CodeBox.PasswordChar = _askingPassword ? '•' : default;
            CodeBox.PlaceholderText = Texts.Get(_askingPassword ? "ui.password" : "ui.code");
            TextInputOptions.SetContentType(CodeBox, _askingPassword ? TextInputContentType.Password : TextInputContentType.Digits);
            if (_askingPassword)
            {
                CodeText.Text = Texts.Get(retry ? "code.passwordWrong" : "code.passwordEnter");
                SetStatus(Texts.Get(retry ? "code.passwordWrongStatus" : "code.passwordNeeded"));
            }
            else
            {
                CodeText.Text = retry
                    ? Texts.Get("code.wrong")
                    : Texts.Get("code.enter");
                SetStatus(Texts.Get(retry ? "code.wrongStatus" : "code.enterStatus"));
            }
            CodeBox.Focus();
        });
        return code.Task;
    }

    private void OnCode(object? sender, RoutedEventArgs e) => SendCode();

    private void OnCancelCode(object? sender, RoutedEventArgs e) => CancelCode();

    /// <summary>Sin el código la TV no deja seguir: se detiene la conexión.</summary>
    private void CancelCode()
    {
        CodePanel.IsVisible = false;
        SetStatus(Texts.Get("status.stopping"));
        _mirror?.Cancel();
    }

    private void OnCodeKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            SendCode();
    }

    private void SendCode()
    {
        // Una contraseña se envía tal cual: los espacios pueden ser parte de ella.
        string code = _askingPassword ? CodeBox.Text ?? "" : (CodeBox.Text ?? "").Trim();
        if (_askingPassword ? code.Length == 0 : code.Length != CodeLength)
        {
            SetStatus(Texts.Get(_askingPassword ? "code.passwordMissing" : "code.codeMissing"));
            return;
        }
        CodeBox.Text = "";
        CodePanel.IsVisible = false;
        SetStatus(Texts.Get("status.connectingTv"));
        _code?.TrySetResult(code);
    }

    // --- Duplicado ----------------------------------------------------------------------------

    private void OnShare(object? sender, RoutedEventArgs e)
    {
        if (Selected is not { } row || Mirroring || _installing || ExtendNeedsSetup)
            return;
        Credentials? credentials = CredentialStore.Find(row.Device.Identifiers);
        if (credentials is null && row.Device.NeedsPairing)
        {
            SetStatus(Texts.Get("status.pairFirst"));
            return;
        }

        _lastDevice = row.Device.Id;
        SaveSettings();
        _live = new LiveMirror(VideoFor(row), NetworkFor(row));
        _mirrorRow = row;
        ShareButton.IsEnabled = false;
        NowPlaying.IsVisible = true;
        NowPlayingTarget.Text = Texts.Format("now.connecting", row.Name);
        SetStatus("");
        _mirror = new CancellationTokenSource();
        _mirrorTask = RunMirrorAsync(row, credentials, _live, _mirror);
        UpdateExtendSetup();
    }

    private async Task RunMirrorAsync(DeviceRow row, Credentials? credentials, LiveMirror live, CancellationTokenSource stop)
    {
        string result;
        try
        {
            var callbacks = new MirrorCallbacks
            {
                AskCode = AskCodeAsync,
                Log = LogFromAnyThread,
                Started = () => Dispatcher.UIThread.Post(() => NowPlayingTarget.Text =
                    Texts.Format(live.CurrentVideo().Options.Extend ? "now.extended" : "now.sharing", row.Name)),
                Applying = () => Dispatcher.UIThread.Post(() => NowPlayingTarget.Text = Texts.Format("now.applying", row.Name)),
                Reconnecting = () => Dispatcher.UIThread.Post(() => NowPlayingTarget.Text = Texts.Format("now.reconnecting", row.Name)),
            };
            await Task.Run(() => _platform.MirrorAsync(row.Device, credentials, live, callbacks, stop.Token));
            result = Texts.Get("result.ended");
        }
        catch (OperationCanceledException)
        {
            result = Texts.Get("result.stopped");
        }
        catch (Exception ex) when (ex is IOException or SocketException or PairingException or Win32Exception
            or PlatformNotSupportedException or FormatException)
        {
            result = Texts.Format("result.failed", ex.Message);
            Log(result);
        }
        CodePanel.IsVisible = false;
        NowPlaying.IsVisible = false;
        _live = null;
        _mirrorRow = null;
        SetStatus(result);
        stop.Dispose();
        // Aquí la tarea aún no consta como terminada: los botones se actualizan justo después.
        Dispatcher.UIThread.Post(UpdateExtendSetup);
    }

    private void OnStop(object? sender, RoutedEventArgs e)
    {
        SetStatus(Texts.Get("status.stopping"));
        _mirror?.Cancel();
    }

    /// <summary>Detiene lo que esté en marcha. Termina tras el TEARDOWN y tras restaurar el audio del equipo.</summary>
    public Task ShutdownAsync()
    {
        _closing.Cancel();
        if (!Mirroring)
            return Task.CompletedTask;
        _mirror?.Cancel();
        return _mirrorTask!;
    }
}
