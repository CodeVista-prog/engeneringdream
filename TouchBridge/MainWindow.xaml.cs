using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TouchBridge;

public partial class MainWindow : Window
{
    private readonly Dictionary<int, Point> _touchPoints = [];
    private readonly Dictionary<int, Point> _screenTouchPoints = [];
    private RemoteClient? _client;
    private RemoteReceiver? _receiver;
    private X509Certificate2? _receiverCertificate;
    private string? _receiverCode;
    private bool _gestureMoved;
    private bool _twoFingerTapCandidate;
    private bool _fusionDragStarted;
    private bool _fusionPanStarted;
    private Point _gestureStart;
    private Point _touchOrigin;
    private Point _lastCentroid;
    private Point _screenTouchOrigin;
    private Point _screenScrollCentroid;
    private long _screenTouchDownTick;
    private double _lastPinchDistance;
    private double _screenPinchDistance;
    private bool _screenMoved;
    private bool _screenDragStarted;
    private bool _screenPanStarted;
    private bool _screenTwoFingerTapCandidate;
    private long _screenTwoFingerTapDownTick;
    private bool _dragLockActive;
    private long _touchDownTick;
    private long _twoFingerTapDownTick;
    private double _pointerAccumulatorX;
    private double _pointerAccumulatorY;
    private double _pinchWheelAccumulator;
    private double _screenPinchWheelAccumulator;
    private int _screenSharingEnabled;
    private int _screenFrameUpdatePending;
    private BitmapSource? _latestScreenFrame;
    private Point _mouseTrackPoint;
    private bool _mouseTrackStarted;
    private bool _mouseDragStarted;
    private bool _mouseRightClickPending;
    private bool _isShuttingDown;
    private bool _allowClose;
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TouchBridge",
        "settings.json");

    public MainWindow()
    {
        InitializeComponent();
        LoadSavedAddress();
        RefreshOwnIp();
        GestureMode_Checked(this, new RoutedEventArgs());
        UpdateMode();
    }

    private bool IsFusionMode => FusionModeButton.IsChecked == true;
    private bool IsReceiverMode => ReceiverModeButton.IsChecked == true;

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (IsInitialized)
        {
            UpdateMode();
            if (IsReceiverMode && _receiver is null)
            {
                try
                {
                    StartReceiver();
                    UpdateMode();
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or
                                           System.Net.Sockets.SocketException or
                                           System.Security.Cryptography.CryptographicException)
                {
                    SetStatus($"Empfänger konnte nicht gestartet werden: {ex.Message}");
                }
            }
        }
    }

    private void UpdateMode()
    {
        ControllerPanel.Visibility = IsReceiverMode ? Visibility.Collapsed : Visibility.Visible;
        ReceiverPanel.Visibility = IsReceiverMode ? Visibility.Visible : Visibility.Collapsed;
        AddressBox.IsEnabled = _client is null;
        CodeBox.IsEnabled = _client is null;
        QuickControlsExpander.IsEnabled = true;
        if (IsReceiverMode)
        {
            RefreshOwnIp();
        }
        ConnectionButton.Content = IsReceiverMode
            ? (_receiver is null ? "Empfänger starten" : "Empfänger stoppen")
            : (_client is null ? "Verbinden" : "Trennen");
        SurfaceStatusText.Text = _client is null ? "Nicht verbunden" : "Verbunden";
        ConnectionStatusText.Text = _client is null
            ? (_receiver is null ? "Getrennt" : "Empfänger aktiv")
            : "Verbunden";
        bool active = _client is not null || _receiver is not null;
        ConnectionIndicator.Fill = !active
            ? new SolidColorBrush(Color.FromRgb(99, 112, 131))
            : _client is not null
                ? new SolidColorBrush(Color.FromRgb(85, 214, 194))
                : new SolidColorBrush(Color.FromRgb(111, 154, 211));
        ConnectionButton.Background = active
            ? new SolidColorBrush(Color.FromRgb(62, 62, 68))
            : new SolidColorBrush(Color.FromRgb(241, 241, 243));
        ConnectionButton.Foreground = active
            ? new SolidColorBrush(Color.FromRgb(245, 245, 247))
            : new SolidColorBrush(Color.FromRgb(23, 23, 26));
        TouchSurface.Opacity = IsReceiverMode || _client is not null ? 1.0 : 0.72;
        if (IsReceiverMode)
        {
            ScreenPlaceholderHint.Text = "Steuer-PC verbinden; Bildschirmübertragung am Empfänger freigeben";
        }
        else if (_client is null)
        {
            ScreenPlaceholderHint.Text = "Verbinden und Bildschirmfreigabe am Ziel-PC aktivieren";
        }

        bool canChangeMode = _receiver is null && _client is null;
        ControllerModeButton.IsEnabled = canChangeMode;
        ReceiverModeButton.IsEnabled = canChangeMode;
    }

    private void GestureMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
        {
            return;
        }

        GestureHelpText.Text = IsFusionMode
            ? "Ein Finger: Orbit  ·  Zwei Finger: Pan / Zoom  ·  Tippen: Klicken"
            : "Ein Finger: Cursor  ·  Tippen: Klick  ·  Zwei Finger: Scrollen / Rechtsklick";
        DragLockButton.IsEnabled = !IsFusionMode;
        if (IsFusionMode && _dragLockActive)
        {
            DragLockButton.IsChecked = false;
        }
    }

    private void RefreshOwnIp_Click(object sender, RoutedEventArgs e) => RefreshOwnIp();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed &&
            !IsInteractiveElement(e.OriginalSource as DependencyObject, TitleBar))
        {
            DragMove();
        }
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void LoadSavedAddress()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return;
            }

            using FileStream stream = File.OpenRead(_settingsPath);
            if (JsonSerializer.Deserialize<Dictionary<string, string>>(stream) is { } settings &&
                settings.TryGetValue("address", out string? address))
            {
                AddressBox.Text = address;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   JsonException)
        {
            AddressBox.Text = string.Empty;
            SetStatus($"Letztes Ziel konnte nicht geladen werden: {ex.Message}");
        }
    }

    private void SaveSavedAddress(string address)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            var settings = new Dictionary<string, string> { ["address"] = address };
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Letztes Ziel konnte nicht gespeichert werden.");
        }
    }

    private void CodeBox_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = e.Text.Any(character => character is < '0' or > '9');
    }

    private void CodeBox_Pasting(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.SourceDataObject.GetDataPresent(DataFormats.Text))
        {
            e.CancelCommand();
            return;
        }

        string text = e.SourceDataObject.GetData(DataFormats.Text) as string ?? string.Empty;
        if (text.Any(character => character is < '0' or > '9'))
        {
            e.CancelCommand();
            SetStatus("Der Verbindungscode darf nur aus Ziffern bestehen.");
        }
    }

    private async void FindUsbAddress_Click(object sender, RoutedEventArgs e)
    {
        IPAddress[] usbAddresses = RemoteSecurity.GetUsbAddresses().ToArray();
        if (usbAddresses.Length == 0)
        {
            const string message =
                "Kein USB-Netzwerkadapter erkannt. Ein normales USB-A-zu-C-Kabel verbindet PCs nicht als Netzwerk; USB-Ethernet/RNDIS oder ein USB-Linkkabel ist erforderlich.";
            SetStatus(message);
            SurfaceStatusText.Text = "USB-Netzwerk fehlt";
            return;
        }

        ConnectionButton.IsEnabled = false;
        try
        {
            SetStatus("Suche TouchBridge auf dem USB-Netzwerk...");
            IPAddress? found = null;
            foreach (IPAddress usbAddress in usbAddresses)
            {
                IPAddress[] candidates = RemoteSecurity.GetUsbCandidateAddresses(usbAddress).ToArray();
                IPAddress[] prioritized = candidates
                    .OrderBy(candidate => candidate.GetAddressBytes()[3] == 1 ? 0 :
                                          candidate.GetAddressBytes()[3] == 2 ? 1 :
                                          candidate.GetAddressBytes()[3] == 254 ? 2 : 3)
                    .ToArray();

                var probes = prioritized.Select(async candidate =>
                {
                    using var client = new System.Net.Sockets.TcpClient();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
                    try
                    {
                        await client.ConnectAsync(candidate, RemoteSecurity.Port, timeout.Token);
                        return candidate;
                    }
                    catch (Exception ex) when (ex is System.Net.Sockets.SocketException or
                                               TimeoutException or
                                               OperationCanceledException or
                                               IOException)
                    {
                        return null;
                    }
                }).ToArray();

                IPAddress?[] results = await Task.WhenAll(probes);
                found = results.FirstOrDefault(candidate => candidate is not null);
                if (found is not null)
                {
                    break;
                }
            }

            if (found is null)
            {
                SetStatus("Kein TouchBridge-Empfänger über USB gefunden.");
                return;
            }

            AddressBox.Text = found.ToString();
            SaveSavedAddress(found.ToString());
            SetStatus($"USB-Empfänger gefunden: {found}");
        }
        finally
        {
            ConnectionButton.IsEnabled = true;
        }
    }

    private void PasteCode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string text = Clipboard.GetText();
            MatchCollection codeMatches = Regex.Matches(text, @"(?<!\d)\d{6}(?!\d)");
            if (codeMatches.Count != 1)
            {
                SetStatus("Bitte genau einen sechsstelligen Verbindungscode in die Zwischenablage kopieren.");
                return;
            }

            MatchCollection addressMatches = Regex.Matches(text, @"(?<![\d.])(?:25[0-5]|2[0-4]\d|1?\d{1,2})(?:\.(?:25[0-5]|2[0-4]\d|1?\d{1,2)){3}(?![\d.])");
            if (addressMatches.Count >= 1 &&
                IPAddress.TryParse(addressMatches[0].Value, out IPAddress? address) &&
                address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                RemoteSecurity.IsPrivateAddress(address))
            {
                AddressBox.Text = address.ToString();
                CodeBox.Text = codeMatches[0].Value;
                SaveSavedAddress(address.ToString());
                SetStatus("IP-Adresse und Verbindungscode eingefügt.");
            }
            else
            {
                CodeBox.Text = codeMatches[0].Value;
                SetStatus("Verbindungscode eingefügt.");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or
                                   System.Runtime.InteropServices.ExternalException)
        {
            SetStatus($"Code konnte nicht aus der Zwischenablage gelesen werden: {ex.Message}");
        }
    }

    private void CopyPairingData_Click(object sender, RoutedEventArgs e)
    {
        CopyPairingData(RemoteSecurity.GetConnectionAddresses().FirstOrDefault(), "bevorzugte");
    }

    private void CopyWifiPairingData_Click(object sender, RoutedEventArgs e)
    {
        CopyPairingData(RemoteSecurity.GetWifiAddresses().FirstOrDefault(), "WLAN");
    }

    private void CopyPairingData(IPAddress? selectedAddress, string networkName)
    {
        if (string.IsNullOrWhiteSpace(_receiverCode))
        {
            SetStatus("Der Empfänger ist noch nicht gestartet.");
            return;
        }

        if (selectedAddress is null)
        {
            SetStatus(networkName == "WLAN"
                ? "Keine aktive private WLAN-Adresse gefunden. Beide PCs mit demselben WLAN verbinden."
                : "Keine geeignete private IPv4-Adresse gefunden.");
            return;
        }

        try
        {
            Clipboard.SetText($"IP: {selectedAddress}\nCODE: {_receiverCode}");
            SetStatus($"{networkName}-IP-Adresse und Verbindungscode kopiert.");
        }
        catch (System.Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            SetStatus("Verbindungsdaten konnten nicht kopiert werden.");
        }
    }

    private void RefreshOwnIp()
    {
        if (!IsInitialized)
        {
            return;
        }

        OwnIpText.Text = RemoteSecurity.GetConnectionAddresses()
            .Select(address => address.ToString())
            .FirstOrDefault() ?? "Keine private IPv4-Adresse gefunden";
        OwnIpText.ToolTip = OwnIpText.Text;
    }

    private async void ConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        bool isConnecting = !IsReceiverMode && _client is null;
        string? connectionFailure = null;
        if (isConnecting)
        {
            string target = AddressBox.Text.Trim();
            ConnectionButton.Content = "Verbinde…";
            SurfaceStatusText.Text = "Verbindung wird aufgebaut";
            ConnectionStatusText.Text = "Verbindet…";
            SetStatus($"Verbindungsversuch zu {target}:{RemoteSecurity.Port} läuft…");
        }

        ConnectionButton.IsEnabled = false;
        try
        {
            if (IsReceiverMode)
            {
                if (_receiver is null)
                {
                    StartReceiver();
                }
                else
                {
                    await StopReceiverAsync();
                }
            }
            else if (_client is null)
            {
                await ConnectAsync();
            }
            else
            {
                await DisconnectAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or
                                   System.Net.Sockets.SocketException or
                                   System.Security.Authentication.AuthenticationException or
                                   System.Security.Cryptography.CryptographicException or
                                   TimeoutException or ObjectDisposedException)
        {
            connectionFailure = ex.Message;
            string usbHint = RemoteSecurity.GetUsbAddresses().Any()
                ? string.Empty
                : " USB-Hinweis: Ein normales USB-A-zu-C-Kabel stellt zwischen PCs kein Netzwerk bereit; USB-Ethernet/RNDIS oder ein USB-Linkkabel ist nötig.";
            SetStatus($"Verbindung fehlgeschlagen: {ex.Message}{usbHint}");
        }
        finally
        {
            ConnectionButton.IsEnabled = true;
            UpdateMode();
            if (connectionFailure is not null)
            {
                SurfaceStatusText.Text = "Verbindung fehlgeschlagen";
                ConnectionStatusText.Text = "Fehler";
                ConnectionIndicator.Fill = new SolidColorBrush(Color.FromRgb(235, 87, 87));
            }
        }
    }

    private void StartReceiver()
    {
        string code = RemoteSecurity.GeneratePairingCode();
        X509Certificate2 certificate = RemoteSecurity.CreateEphemeralCertificate();
        ScreenShareCheckBox.IsChecked = false;
        var receiver = new RemoteReceiver(
            certificate,
            code,
            ApproveIncomingConnectionAsync,
        () => Volatile.Read(ref _screenSharingEnabled) != 0,
        () => Dispatcher.BeginInvoke(() => ScreenShareCheckBox.IsChecked = false),
            message => Dispatcher.BeginInvoke(() => SetStatus(message)));
        try
        {
            receiver.Start();
        }
        catch
        {
            certificate.Dispose();
            throw;
        }

        _receiverCode = code;
        _receiverCertificate = certificate;
        _receiver = receiver;
        ReceiverDetailsText.Text = $"Code: {code}";
        ReceiverFingerprintText.Text = RemoteSecurity.GetFingerprint(certificate);
        ReceiverFingerprintPanel.Visibility = Visibility.Visible;
        SetStatus("Empfänger läuft. Verbindung am Ziel-PC jeweils bestätigen.");
    }

    private async Task StopReceiverAsync()
    {
        if (_receiver is not null)
        {
            await _receiver.StopAsync();
            _receiver = null;
        }

        RemoteInputInjector.ReleaseAll();
        _receiverCertificate?.Dispose();
        _receiverCertificate = null;
        _receiverCode = null;
        ScreenShareCheckBox.IsChecked = false;
        ReceiverDetailsText.Text = "Noch nicht gestartet";
        ReceiverFingerprintText.Text = string.Empty;
        ReceiverFingerprintPanel.Visibility = Visibility.Collapsed;
        SetStatus("Empfänger beendet.");
    }

    private void HandleClientConnectionLost()
    {
        if (Dispatcher.CheckAccess())
        {
            _ = DisconnectAsync();
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => _ = DisconnectAsync());
    }

    private async Task ConnectAsync()
    {
        if (string.IsNullOrWhiteSpace(AddressBox.Text) ||
            !IPAddress.TryParse(AddressBox.Text.Trim(), out IPAddress? address) ||
            address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            !RemoteSecurity.IsPrivateAddress(address))
        {
            throw new InvalidOperationException("Bitte eine gültige private IPv4-Adresse des Ziel-PCs eingeben.");
        }

        string code = CodeBox.Text.Trim();
        if (code.Length != 6 || !code.All(char.IsAsciiDigit))
        {
            throw new InvalidOperationException("Der Verbindungscode muss aus genau sechs Ziffern bestehen.");
        }

        _client = await RemoteClient.ConnectAsync(
            address,
            code,
            ConfirmCertificateFingerprint,
            message => Dispatcher.BeginInvoke(() => SetStatus(message)),
            ReceiveScreenFrame);
        _client.ConnectionLost += HandleClientConnectionLost;
        SaveSavedAddress(address.ToString());
        SetStatus($"Verbunden mit {address}");
        SurfaceStatusText.Text = $"Verbunden mit {address}";
        ScreenPlaceholderHint.Text = "Warte auf Bildschirmfreigabe am Ziel-PC";
        UpdateMode();
    }

    private async Task DisconnectAsync()
    {
        _dragLockActive = false;
        DragLockButton.IsChecked = false;
        _touchPoints.Clear();
        _screenTouchPoints.Clear();
        _gestureMoved = false;
        _twoFingerTapCandidate = false;
        _fusionDragStarted = false;
        _fusionPanStarted = false;
        _screenMoved = false;
        _screenDragStarted = false;
        _screenPanStarted = false;
        _screenTwoFingerTapCandidate = false;
        if (_client is not null)
        {
            RemoteClient client = _client;
            client.ConnectionLost -= HandleClientConnectionLost;
            await client.DisposeAsync();
            _client = null;
        }

        SetStatus("Verbindung getrennt.");
        SurfaceStatusText.Text = "Nicht verbunden";
        UpdateMode();
    }

    private bool ConfirmCertificateFingerprint(string fingerprint)
    {
        return Dispatcher.Invoke(() =>
        {
            MessageBoxResult result = MessageBox.Show(
                this,
                $"Vergleiche den folgenden SHA-256-Fingerabdruck mit dem Wert, der im Empfängerfenster angezeigt wird:\n\n{fingerprint}\n\nNur bei Übereinstimmung fortfahren.",
                "Zertifikat des Ziel-PCs bestätigen",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            return result == MessageBoxResult.Yes;
        });
    }

    private Task<bool> ApproveIncomingConnectionAsync(string clientAddress)
    {
        return Dispatcher.InvokeAsync(() =>
        {
            MessageBoxResult result = MessageBox.Show(
                this,
                $"Ein Gerät aus deinem privaten Netzwerk ({clientAddress}) möchte diesen PC steuern.\n\n" +
                "Wenn „Bildschirm übertragen“ aktiviert ist, wird der Desktop während dieser Sitzung zusätzlich live gesendet. " +
                "Du kannst die Freigabe jederzeit ausschalten.\n\nNur bestätigen, wenn du die Verbindung gerade selbst gestartet hast.",
                "Eingehende Steuerung bestätigen",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            return result == MessageBoxResult.Yes;
        }).Task;
    }

    private void TouchSurface_TouchDown(object sender, TouchEventArgs e)
    {
        if (IsControlPanelTouch(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (_client is null)
        {
            SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            e.Handled = true;
            return;
        }

        Point point = e.GetTouchPoint(TouchSurface).Position;
        _touchPoints[e.TouchDevice.Id] = point;
        e.TouchDevice.Capture(TouchSurface);
        if (_touchPoints.Count == 1)
        {
            _gestureStart = point;
            _touchOrigin = point;
            _gestureMoved = false;
            _fusionDragStarted = false;
            _touchDownTick = Environment.TickCount64;
            _pointerAccumulatorX = 0;
            _pointerAccumulatorY = 0;
            _pinchWheelAccumulator = 0;
        }
        else if (_touchPoints.Count == 2)
        {
            bool alreadyMoved = _gestureMoved;
            Point[] points = _touchPoints.Values.ToArray();
            _lastCentroid = GetCentroid(points);
            _lastPinchDistance = GetDistance(points[0], points[1]);
            _gestureMoved = alreadyMoved;
            _twoFingerTapDownTick = Environment.TickCount64;
            _twoFingerTapCandidate = !IsFusionMode && !alreadyMoved &&
                                     _touchPoints.Count == 2;
            _fusionPanStarted = false;
            _fusionDragStarted = false;
            _pinchWheelAccumulator = 0;
        }
        else
        {
            _twoFingerTapCandidate = false;
        }

        e.Handled = true;
    }

    private void TouchSurface_TouchMove(object sender, TouchEventArgs e)
    {
        if (!_touchPoints.ContainsKey(e.TouchDevice.Id))
        {
            return;
        }

        Point point = e.GetTouchPoint(TouchSurface).Position;
        _touchPoints[e.TouchDevice.Id] = point;
        if (_client is null)
        {
            e.Handled = true;
            return;
        }

        if (_touchPoints.Count == 1)
        {
            Point delta = Subtract(point, _gestureStart);
            if (GetDistance(point, _touchOrigin) > 10)
            {
                _gestureMoved = true;
            }

            if (IsFusionMode)
            {
                if (_gestureMoved)
                {
                    if (!_fusionDragStarted)
                    {
                        SendButton("middle", true);
                        _fusionDragStarted = true;
                    }

                    SendMove(delta);
                    _gestureStart = point;
                }
            }
            else
            {
                if (GetDistance(point, _touchOrigin) > 8)
                {
                    _gestureMoved = true;
                }

                SendMove(delta);
                _gestureStart = point;
            }
        }
        else if (_touchPoints.Count == 2)
        {
            Point[] points = _touchPoints.Values.ToArray();
            Point centroid = GetCentroid(points);
            double distance = GetDistance(points[0], points[1]);
            double pinchDelta = distance - _lastPinchDistance;

            if (IsFusionMode)
            {
                if (Math.Abs(pinchDelta) > 3)
                {
                    _pinchWheelAccumulator += pinchDelta * 1.8;
                    if (Math.Abs(_pinchWheelAccumulator) >= 18)
                    {
                        int wheel = Math.Clamp((int)_pinchWheelAccumulator, -240, 240);
                        SendWheel(0, wheel);
                        _pinchWheelAccumulator = 0;
                    }

                    _lastPinchDistance = distance;
                    _gestureMoved = true;
                    if (_fusionPanStarted)
                    {
                        SendButton("middle", false);
                        SendKey(0x10, false);
                        _fusionPanStarted = false;
                    }
                }
                else
                {
                    Point delta = Subtract(centroid, _lastCentroid);
                    if (GetDistance(centroid, _lastCentroid) > 3)
                    {
                        if (!_fusionPanStarted)
                        {
                            SendKey(0x10, true);
                            SendButton("middle", true);
                            _fusionPanStarted = true;
                        }

                        SendMove(delta);
                        _gestureMoved = true;
                    }
                }
            }
            else
            {
                Point delta = Subtract(centroid, _lastCentroid);
                if (Math.Abs(delta.Y) > 1.5)
                {
                    SendWheel(0, Math.Clamp((int)(-delta.Y * ScrollSensitivitySlider.Value), -240, 240));
                    _gestureMoved = true;
                    _twoFingerTapCandidate = false;
                }

                if (Math.Abs(delta.X) > 1.5)
                {
                    SendWheel(Math.Clamp((int)(delta.X * ScrollSensitivitySlider.Value), -240, 240), 0);
                    _gestureMoved = true;
                    _twoFingerTapCandidate = false;
                }
            }

            _lastCentroid = centroid;
            _lastPinchDistance = distance;
        }

        e.Handled = true;
    }

    private void TouchSurface_TouchUp(object sender, TouchEventArgs e)
    {
        _touchPoints.Remove(e.TouchDevice.Id);
        e.TouchDevice.Capture(null);

        if (_touchPoints.Count == 0)
        {
            if (IsFusionMode)
            {
                if (_fusionDragStarted)
                {
                    SendButton("middle", false);
                }

                if (_fusionPanStarted)
                {
                    SendButton("middle", false);
                    SendKey(0x10, false);
                }
                
                if (!_gestureMoved && _client is not null)
                {
                    SendButton("left", true);
                    SendButton("left", false);
                }
            }
            else if (_twoFingerTapCandidate &&
                     !_gestureMoved &&
                     Environment.TickCount64 - _twoFingerTapDownTick <= 500 &&
                     _client is not null)
            {
                SendButton("right", true);
                SendButton("right", false);
            }
            else if (!_gestureMoved &&
                     Environment.TickCount64 - _touchDownTick <= 500 &&
                     !_dragLockActive &&
                     _client is not null)
            {
                SendButton("left", true);
                SendButton("left", false);
            }

            _fusionDragStarted = false;
            _fusionPanStarted = false;
            _twoFingerTapCandidate = false;
        }

        e.Handled = true;
    }

    private void TouchSurface_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsControlPanelTouch(e.OriginalSource as DependencyObject))
        {
            TouchSurface.Focus();
        }

        if (_client is null || IsControlPanelTouch(e.OriginalSource as DependencyObject))
        {
            if (_client is null)
            {
                SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            }
            return;
        }

        Point point = e.GetPosition(TouchSurface);
        _mouseTrackPoint = point;
        _mouseTrackStarted = true;
        _mouseDragStarted = false;
        _mouseRightClickPending = e.ChangedButton == MouseButton.Right;
        if (e.ChangedButton == MouseButton.Left)
        {
            TouchSurface.CaptureMouse();
        }
        else if (e.ChangedButton == MouseButton.Right)
        {
            SendButton("right", true);
            SendButton("right", false);
            _mouseTrackStarted = false;
            _mouseRightClickPending = false;
        }
        e.Handled = true;
    }

    private void TouchSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_mouseTrackStarted || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        Point point = e.GetPosition(TouchSurface);
        Point delta = Subtract(point, _mouseTrackPoint);
        if (GetDistance(point, _mouseTrackPoint) > 3)
        {
            if (!_mouseDragStarted)
            {
                if (!_dragLockActive)
                {
                    SendButton("left", true);
                }
                _mouseDragStarted = true;
            }

            SendMove(delta);
        }

        _mouseTrackPoint = point;
        e.Handled = true;
    }

    private void TouchSurface_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (TouchSurface.IsMouseCaptured)
        {
            TouchSurface.ReleaseMouseCapture();
        }

        if (_mouseTrackStarted && e.ChangedButton == MouseButton.Left)
        {
            if (_mouseDragStarted)
            {
                if (!_dragLockActive)
                {
                    SendButton("left", false);
                }
            }
            else
            {
                SendButton("left", true);
                SendButton("left", false);
            }
        }

        _mouseTrackStarted = false;
        _mouseDragStarted = false;
        _mouseRightClickPending = false;
        e.Handled = true;
    }

    private void TouchSurface_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_client is null)
        {
            SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            e.Handled = true;
            return;
        }

        int delta = Math.Clamp((int)(e.Delta * ScrollSensitivitySlider.Value / 2), -240, 240);
        SendWheel(0, delta);
        e.Handled = true;
    }

    private bool IsControlPanelTouch(DependencyObject? source)
        => IsInteractiveElement(source, TouchSurface);

    private static bool IsInteractiveElement(DependencyObject? source, DependencyObject root)
    {
        while (source is not null && !ReferenceEquals(source, root))
        {
            if (source is Control)
            {
                return true;
            }

            source = source is FrameworkContentElement contentElement
                ? contentElement.Parent
                : source is Visual or System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(source)
                    : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private void MouseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            return;
        }

        if (sender is not FrameworkElement { Tag: string button })
        {
            return;
        }

        if (_dragLockActive && button == "left")
        {
            SetStatus("Ziehmodus aktiv. Tippe auf „Ziehen halten“, um ihn zu beenden.");
            return;
        }

        bool pressed = SendButton(button, true);
        bool released = SendButton(button, false);
        if (pressed && released)
        {
            SetStatus(button switch
            {
                "left" => "Linksklick gesendet.",
                "middle" => "Mittelklick gesendet.",
                _ => "Rechtsklick gesendet."
            });
        }
    }

    private void ReleaseAll_Click(object sender, RoutedEventArgs e)
    {
        if (_client?.TrySend(new { type = "release" }) != true)
        {
            SetStatus("Keine aktive Verbindung.");
        }
        else
        {
            SetStatus("Maus- und Tasteneingaben losgelassen.");
        }

        _dragLockActive = false;
        DragLockButton.IsChecked = false;
    }

    private void Shortcut_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            return;
        }

        if (sender is not FrameworkElement { Tag: string shortcut })
        {
            return;
        }

        string[] parts = shortcut.Split('+');
        int[] keys = parts.Select(GetVirtualKey).ToArray();
        bool sent = true;
        foreach (int key in keys)
        {
            sent = SendKey(key, true) && sent;
        }

        foreach (int key in keys.Reverse())
        {
            sent = SendKey(key, false) && sent;
        }

        if (sent)
        {
            SetStatus($"Tastenkombination {shortcut} übermittelt.");
        }
    }

    private void Launch_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            return;
        }

        if (sender is FrameworkElement { Tag: string tag } &&
            tag.StartsWith("launcher:", StringComparison.Ordinal))
        {
            string app = tag["launcher:".Length..];
            SendRemoteCommand(new { type = "launch", app }, "Startbefehl an Empfänger übermittelt.");
        }
    }

    private void WindowAction_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            return;
        }

        if (sender is FrameworkElement { Tag: string action })
        {
            SendRemoteCommand(new { type = "window", action }, "Fensterbefehl an Empfänger übermittelt.");
        }
    }

    private void ReleaseRemote_Click(object sender, RoutedEventArgs e)
    {
        if (_client?.TrySend(new { type = "release" }) != true)
        {
            SetStatus("Keine aktive Verbindung.");
        }
    }

    private void CustomCommand_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            return;
        }

        if (FindName("CustomCommandBox") is not TextBox commandBox)
        {
            return;
        }

        string command = commandBox.Text.Trim();
        if (command.Length is 0 or > 160)
        {
            SetStatus("Startbefehl muss zwischen 1 und 160 Zeichen lang sein.");
            return;
        }

        string[] allowed = ["calc", "notepad", "explorer", "mspaint", "cmd", "powershell", "wt", "code", "msedge", "chrome", "firefox"];
        if (!allowed.Contains(command.Split(' ', 2)[0], StringComparer.OrdinalIgnoreCase))
        {
            SetStatus("Dieser Startbefehl ist aus Sicherheitsgründen nicht erlaubt.");
            return;
        }

        SendRemoteCommand(new { type = "custom-launch", command }, "Startbefehl an Empfänger übermittelt.");
    }

    private void SystemAction_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            return;
        }

        if (sender is not FrameworkElement { Tag: string action })
        {
            return;
        }

        if (action is "restart" or "shutdown")
        {
            string title = action == "restart" ? "PC neu starten?" : "PC herunterfahren?";
            MessageBoxResult result = MessageBox.Show(
                this,
                $"{title}\n\nDiese Aktion wird sofort am Ziel-PC ausgeführt.",
                "TouchBridge Sicherheitsabfrage",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (result != MessageBoxResult.Yes)
            {
                return;
            }
        }

        SendRemoteCommand(new { type = "system", action }, "PC-Befehl an Empfänger übermittelt.");
    }

    private void SendText_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null)
        {
            SetStatus("Bitte zuerst eine Verbindung zum Empfänger herstellen.");
            return;
        }

        if (TextToSendBox.Text.Length > 512)
        {
            SetStatus("Text senden ist auf 512 Zeichen pro Vorgang begrenzt.");
            return;
        }

        SendRemoteCommand(new { type = "text", text = TextToSendBox.Text }, "Text an Empfänger übermittelt.");
    }

    private bool SendRemoteCommand(object command, string confirmation)
    {
        if (_client?.TrySend(command) != true)
        {
            if (_client is null)
            {
                SetStatus("Keine aktive Verbindung.");
            }

            return false;
        }

        SetStatus(confirmation);
        return true;
    }

    private void SendMove(Point delta)
    {
        _pointerAccumulatorX += delta.X * PointerSensitivitySlider.Value;
        _pointerAccumulatorY += delta.Y * PointerSensitivitySlider.Value;

        int dx = 0;
        int dy = 0;
        if (Math.Abs(_pointerAccumulatorX) >= 1)
        {
            dx = Math.Clamp((int)Math.Round(_pointerAccumulatorX), -500, 500);
            _pointerAccumulatorX -= dx;
        }
        if (Math.Abs(_pointerAccumulatorY) >= 1)
        {
            dy = Math.Clamp((int)Math.Round(_pointerAccumulatorY), -500, 500);
            _pointerAccumulatorY -= dy;
        }

        if (dx != 0 || dy != 0)
        {
            _client?.TrySend(new { type = "move", dx, dy });
        }
    }

    private bool SendButton(string button, bool down) =>
        _client?.TrySend(new { type = "button", button, down }) == true;

    private void SendWheel(int dx, int dy) =>
        _client?.TrySend(new { type = "wheel", dx, dy });

    private bool SendKey(int key, bool down) =>
        _client?.TrySend(new { type = "key", key, down }) == true;

    private static int GetVirtualKey(string key) => key switch
    {
        "WIN" => 0x5B,
        "ALT" => 0x12,
        "CTRL" => 0x11,
        "SHIFT" => 0x10,
        "TAB" => 0x09,
        "ESC" => 0x1B,
        "P" => 0x50,
        "ENTER" => 0x0D,
        "BACKSPACE" => 0x08,
        "DELETE" => 0x2E,
        "INSERT" => 0x2D,
        "HOME" => 0x24,
        "END" => 0x23,
        "PAGEUP" => 0x21,
        "PAGEDOWN" => 0x22,
        "LEFT" => 0x25,
        "UP" => 0x26,
        "RIGHT" => 0x27,
        "DOWN" => 0x28,
        "C" => 0x43,
        "V" => 0x56,
        "A" => 0x41,
        "I" => 0x49,
        "M" => 0x4D,
        "N" => 0x4E,
        "VOLUMEUP" => 0xAF,
        "VOLUMEDOWN" => 0xAE,
        "VOLUMEMUTE" => 0xAD,
        "MEDIAPREV" => 0xB1,
        "MEDIAPLAY" => 0xB3,
        "MEDIANEXT" => 0xB0,
        "MEDIASTOP" => 0xB2,
        "BRIGHTNESSDOWN" => 0xD8,
        "BRIGHTNESSUP" => 0xD9,
        "R" => 0x52,
        "L" => 0x4C,
        "F4" => 0x73,
        "F5" => 0x74,
        "F11" => 0x7A,
        "K" => 0x4B,
        "D" => 0x44,
        "E" => 0x45,
        "S" => 0x53,
        "Z" => 0x5A,
        "Y" => 0x59,
        "." => 0xBE,
        _ => throw new InvalidOperationException($"Nicht unterstützte Taste: {key}")
    };

    private void SetStatus(string message) => StatusText.Text = message;

    private void Sensitivity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsInitialized)
        {
            return;
        }

        SetStatus($"Zeiger {PointerSensitivitySlider.Value:0.0}× · Scrollen {ScrollSensitivitySlider.Value:0}×");
    }

    private void ScreenShare_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
        {
            return;
        }

        int enabled = ScreenShareCheckBox.IsChecked == true ? 1 : 0;
        Volatile.Write(ref _screenSharingEnabled, enabled);
        ScreenShareIndicator.Fill = enabled == 1
            ? new SolidColorBrush(Color.FromRgb(85, 214, 194))
            : new SolidColorBrush(Color.FromRgb(99, 112, 131));
        SetStatus(enabled == 1
            ? "Bildschirmfreigabe ist für die nächste bestätigte Sitzung erlaubt."
            : "Bildschirmfreigabe ausgeschaltet.");
    }

    private void DragLock_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
        {
            return;
        }

        bool enabled = DragLockButton.IsChecked == true;
        if (enabled && _client is null)
        {
            DragLockButton.IsChecked = false;
            SetStatus("Verbinde zuerst mit einem Empfänger.");
            return;
        }

        _dragLockActive = enabled;
        DragLockButton.Content = enabled ? "Ziehen aktiv" : "Ziehen halten";
        SendButton("left", enabled);
        SetStatus(enabled ? "Linke Maustaste gehalten. Ziehen auf dem Touchfeld." : "Ziehmodus beendet.");
    }

    private void ReceiveScreenFrame(byte[]? jpeg)
    {
        if (jpeg is null)
        {
            _latestScreenFrame = null;
            QueueScreenUiUpdate();
            return;
        }

        try
        {
            using var stream = new MemoryStream(jpeg, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            _latestScreenFrame = bitmap;
            QueueScreenUiUpdate();
        }
        catch (Exception ex) when (ex is IOException or
                                   NotSupportedException or
                                   InvalidOperationException or
                                   ArgumentException or
                                   FormatException)
        {
            Dispatcher.BeginInvoke(() => SetStatus($"Bild konnte nicht angezeigt werden: {ex.Message}"));
        }
    }

    private void QueueScreenUiUpdate()
    {
        if (Interlocked.Exchange(ref _screenFrameUpdatePending, 1) != 0)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            BitmapSource? frame = _latestScreenFrame;
            RemoteScreenImage.Source = frame;
            if (frame is null)
            {
                ScreenPlaceholder.Visibility = Visibility.Visible;
                ScreenStatusText.Text = "Warte auf Freigabe";
                ScreenShareIndicator.Fill = new SolidColorBrush(Color.FromRgb(99, 112, 131));
            }
            else
            {
                ScreenPlaceholder.Visibility = Visibility.Collapsed;
                ScreenStatusText.Text = "LIVE";
                ScreenShareIndicator.Fill = new SolidColorBrush(Color.FromRgb(85, 214, 194));
            }

            Volatile.Write(ref _screenFrameUpdatePending, 0);
        });
    }

    private void ScreenPreview_TouchDown(object sender, TouchEventArgs e)
    {
        if (_client is null || RemoteScreenImage.Source is not BitmapSource)
        {
            SetStatus("Der Zielbildschirm erscheint, sobald die Freigabe aktiv ist.");
            e.Handled = true;
            return;
        }

        Point point = e.GetTouchPoint(ScreenPreviewSurface).Position;
        _screenTouchPoints[e.TouchDevice.Id] = point;
        e.TouchDevice.Capture(ScreenPreviewSurface);
        if (_screenTouchPoints.Count == 1)
        {
            _screenTouchOrigin = point;
            _screenMoved = false;
            _screenDragStarted = false;
            _screenTouchDownTick = Environment.TickCount64;
            _screenPinchWheelAccumulator = 0;
            SendPreviewPointer(point);
        }
        else if (_screenTouchPoints.Count == 2)
        {
            if (_screenDragStarted)
            {
                SendButton("left", false);
                _screenDragStarted = false;
            }

            _screenMoved = false;
            _screenTwoFingerTapCandidate = !IsFusionMode;
            _screenTwoFingerTapDownTick = Environment.TickCount64;
            Point[] points = _screenTouchPoints.Values.ToArray();
            _screenScrollCentroid = GetCentroid(points);
            _screenPinchDistance = GetDistance(points[0], points[1]);
        }

        e.Handled = true;
    }

    private void ScreenPreview_TouchMove(object sender, TouchEventArgs e)
    {
        if (!_screenTouchPoints.ContainsKey(e.TouchDevice.Id))
        {
            return;
        }

        Point point = e.GetTouchPoint(ScreenPreviewSurface).Position;
        _screenTouchPoints[e.TouchDevice.Id] = point;
        if (_screenTouchPoints.Count == 1)
        {
            if (GetDistance(point, _screenTouchOrigin) > 10)
            {
                SendPreviewPointer(point);
                if (!_dragLockActive && !_screenDragStarted)
                {
                    SendButton("left", true);
                    _screenDragStarted = true;
                }
                _screenMoved = true;
            }
        }
        else if (_screenTouchPoints.Count == 2)
        {
            Point[] points = _screenTouchPoints.Values.ToArray();
            Point centroid = GetCentroid(points);
            double pinchDelta = GetDistance(points[0], points[1]) - _screenPinchDistance;
            _screenTwoFingerTapCandidate = false;
            if (IsFusionMode && Math.Abs(pinchDelta) > 3)
            {
                _screenPinchWheelAccumulator += pinchDelta * 1.8;
                if (Math.Abs(_screenPinchWheelAccumulator) >= 18)
                {
                    SendWheel(0, Math.Clamp((int)_screenPinchWheelAccumulator, -240, 240));
                    _screenPinchWheelAccumulator = 0;
                }
                _screenPinchDistance = GetDistance(points[0], points[1]);
                if (_screenPanStarted)
                {
                    SendButton("middle", false);
                    SendKey(0x10, false);
                    _screenPanStarted = false;
                }
            }
            else if (IsFusionMode)
            {
                if (GetDistance(centroid, _screenScrollCentroid) > 3)
                {
                    if (!_screenPanStarted)
                    {
                        SendKey(0x10, true);
                        SendButton("middle", true);
                        _screenPanStarted = true;
                    }

                    SendMove(Subtract(centroid, _screenScrollCentroid));
                    _screenMoved = true;
                }
            }
            else
            {
                int delta = (int)Math.Round((_screenScrollCentroid.Y - centroid.Y) * ScrollSensitivitySlider.Value);
                if (delta != 0)
                {
                    SendWheel(0, Math.Clamp(delta, -240, 240));
                    _screenMoved = true;
                }
            }

            _screenScrollCentroid = centroid;
            _screenPinchDistance = GetDistance(points[0], points[1]);
        }

        e.Handled = true;
    }

    private void ScreenPreview_TouchUp(object sender, TouchEventArgs e)
    {
        _screenTouchPoints.Remove(e.TouchDevice.Id);
        e.TouchDevice.Capture(null);
        if (_screenTouchPoints.Count < 2 && _screenPanStarted)
        {
            SendButton("middle", false);
            SendKey(0x10, false);
            _screenPanStarted = false;
        }

        if (_screenTouchPoints.Count == 0)
        {
            if (_screenDragStarted)
            {
                SendButton("left", false);
                _screenDragStarted = false;
            }
            else if (_screenTwoFingerTapCandidate &&
                     !_screenMoved &&
                     Environment.TickCount64 - _screenTwoFingerTapDownTick <= 500 &&
                     _client is not null)
            {
                SendButton("right", true);
                SendButton("right", false);
            }
            else if (!_screenMoved &&
                     Environment.TickCount64 - _screenTouchDownTick <= 500 &&
                     !_dragLockActive &&
                     _client is not null)
            {
                SendButton("left", true);
                SendButton("left", false);
            }

            _screenMoved = false;
            _screenTwoFingerTapCandidate = false;
        }

        e.Handled = true;
    }

    private void SendPreviewPointer(Point point)
    {
        if (RemoteScreenImage.Source is not BitmapSource image)
        {
            return;
        }

        double scale = Math.Min(
            RemoteScreenImage.ActualWidth / image.PixelWidth,
            RemoteScreenImage.ActualHeight / image.PixelHeight);
        if (scale <= 0)
        {
            return;
        }

        double displayedWidth = image.PixelWidth * scale;
        double displayedHeight = image.PixelHeight * scale;
        double left = (RemoteScreenImage.ActualWidth - displayedWidth) / 2;
        double top = (RemoteScreenImage.ActualHeight - displayedHeight) / 2;
        double normalizedX = Math.Clamp((point.X - left) / displayedWidth, 0, 1);
        double normalizedY = Math.Clamp((point.Y - top) / displayedHeight, 0, 1);
        _client?.TrySend(new
        {
            type = "move-absolute",
            x = (int)Math.Round(normalizedX * 65535),
            y = (int)Math.Round(normalizedY * 65535)
        });
    }

    private static Point GetCentroid(IReadOnlyList<Point> points) =>
        new((points[0].X + points[1].X) / 2, (points[0].Y + points[1].Y) / 2);

    private static double GetDistance(Point first, Point second) =>
        Math.Sqrt(Math.Pow(first.X - second.X, 2) + Math.Pow(first.Y - second.Y, 2));

    private static Point Subtract(Point first, Point second) =>
        new(first.X - second.X, first.Y - second.Y);

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        e.Cancel = true;
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        try
        {
            if (_client is not null)
            {
                await DisconnectAsync();
            }

            if (_receiver is not null)
            {
                await StopReceiverAsync();
            }
        }
        finally
        {
            _allowClose = true;
            _ = Dispatcher.BeginInvoke(Close);
        }
    }
}
