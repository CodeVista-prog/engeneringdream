using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;
using System.Text.Json;
using System.Threading.Channels;

namespace TouchBridge;

internal static class RemoteSecurity
{
    public const int Port = 47631;
    public const int MaximumControlFrameLength = 8192;
    public const int MaximumScreenFrameLength = 1_500_000;
    public const int MaximumEncodedScreenFrameLength = 3_000_000;

    public static string GeneratePairingCode() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public static X509Certificate2 CreateEphemeralCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=TouchBridge receiver",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(12));
    }

    public static string GetFingerprint(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    public static IEnumerable<IPAddress> GetConnectionAddresses()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up &&
                              network.NetworkInterfaceType is not NetworkInterfaceType.Loopback and
                                  not NetworkInterfaceType.Tunnel)
            .SelectMany(network =>
            {
                bool isUsb = IsUsbNetwork(network);
                bool hasGateway = network.GetIPProperties().GatewayAddresses
                    .Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                                    !IPAddress.IsLoopback(gateway.Address));
                int priority = (isUsb ? 1000 : 0) +
                               (hasGateway ? 100 : 0) +
                               (network.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 20 : 0) +
                               (network.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 10 : 0);

                return network.GetIPProperties().UnicastAddresses
                    .Select(address => (Address: address.Address, Priority: priority));
            })
            .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork &&
                           !IPAddress.IsLoopback(item.Address) &&
                           IsPrivateAddress(item.Address))
            .OrderByDescending(item => item.Priority)
            .ThenBy(item => item.Address.ToString(), StringComparer.Ordinal)
            .Select(item => item.Address)
            .Distinct();
    }

    private static bool IsUsbNetwork(NetworkInterface network) =>
        network.Name.Contains("usb", StringComparison.OrdinalIgnoreCase) ||
        network.Description.Contains("usb", StringComparison.OrdinalIgnoreCase) ||
        network.Description.Contains("rndis", StringComparison.OrdinalIgnoreCase) ||
        network.Description.Contains("remote ndis", StringComparison.OrdinalIgnoreCase) ||
        network.Description.Contains("tether", StringComparison.OrdinalIgnoreCase);

    public static IEnumerable<IPAddress> GetUsbAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up && IsUsbNetwork(network))
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork &&
                              !IPAddress.IsLoopback(address) &&
                              IsPrivateAddress(address))
            .Distinct();

    public static IEnumerable<IPAddress> GetWifiAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up &&
                              network.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork &&
                              !IPAddress.IsLoopback(address) &&
                              IsPrivateAddress(address))
            .Distinct();

    public static IEnumerable<IPAddress> GetUsbCandidateAddresses(IPAddress localAddress)
    {
        byte[] bytes = localAddress.GetAddressBytes();
        for (int host = 1; host <= 254; host++)
        {
            if (bytes[3] == host)
            {
                continue;
            }

            yield return new IPAddress(new[] { bytes[0], bytes[1], bytes[2], (byte)host });
        }
    }

    public static bool IsPrivateAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal)
        {
            return false;
        }

        byte[] bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254);
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 &&
               (bytes[0] & 0xFE) == 0xFC;
    }

    public static async Task WriteFrameAsync(
        Stream stream,
        object message,
        CancellationToken cancellationToken,
        int maximumFrameLength = MaximumControlFrameLength)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length is 0 || payload.Length > maximumFrameLength)
        {
            throw new InvalidDataException("Die Nachricht überschreitet das erlaubte Limit.");
        }

        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    public static async Task<JsonDocument> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken,
        int maximumFrameLength = MaximumControlFrameLength)
    {
        byte[] header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > maximumFrameLength)
        {
            throw new InvalidDataException("Ungültige Nachrichtengröße.");
        }

        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return JsonDocument.Parse(payload);
    }
}

internal sealed class RemoteClient : IAsyncDisposable
{
    private readonly TcpClient _tcpClient;
    private readonly SslStream _secureStream;
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(512)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false
    });
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _writerTask;
    private readonly Action<string> _status;
    private readonly Action<byte[]?> _screenFrameReceived;
    private readonly Task _readerTask;
    private int _isDisposed;
    private int _connectionLostNotified;
    public event Action? ConnectionLost;

    private RemoteClient(
        TcpClient tcpClient,
        SslStream secureStream,
        Action<string> status,
        Action<byte[]?> screenFrameReceived)
    {
        _tcpClient = tcpClient;
        _secureStream = secureStream;
        _status = status;
        _screenFrameReceived = screenFrameReceived;
        _writerTask = WriteLoopAsync();
        _readerTask = ReadScreenLoopAsync();
    }

    public static async Task<RemoteClient> ConnectAsync(
        IPAddress address,
        string code,
        Func<string, bool> confirmFingerprint,
        Action<string> status,
        Action<byte[]?> screenFrameReceived)
    {
        Exception? lastException = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            status($"Verbinde mit {address}:{RemoteSecurity.Port} ({attempt}/3)…");
            var tcpClient = new TcpClient(address.AddressFamily) { NoDelay = true };
            tcpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            SslStream? secureStream = null;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(attempt == 1 ? 8 : 6));
                await tcpClient.ConnectAsync(address, RemoteSecurity.Port, timeout.Token);
                secureStream = new SslStream(tcpClient.GetStream(), false, (_, certificate, _, _) =>
                {
                    if (certificate is null)
                    {
                        return false;
                    }

                    string fingerprint = RemoteSecurity.GetFingerprint(certificate);
                    return confirmFingerprint(fingerprint);
                });
                await secureStream.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = address.ToString(),
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    },
                    timeout.Token);
                await RemoteSecurity.WriteFrameAsync(secureStream, new { type = "pair", code }, timeout.Token);
                using JsonDocument response = await RemoteSecurity.ReadFrameAsync(secureStream, timeout.Token);
                if (!response.RootElement.TryGetProperty("ok", out JsonElement ok) || !ok.GetBoolean())
                {
                    string reason = response.RootElement.TryGetProperty("reason", out JsonElement reasonElement)
                        ? reasonElement.GetString() ?? "Verbindung abgelehnt."
                        : "Verbindung abgelehnt.";
                    throw new AuthenticationException(reason);
                }

                return new RemoteClient(tcpClient, secureStream, status, screenFrameReceived);
            }
            catch (AuthenticationException)
            {
                secureStream?.Dispose();
                tcpClient.Dispose();
                throw;
            }
            catch (Exception ex) when (ex is IOException or SocketException or
                                       TimeoutException or OperationCanceledException)
            {
                lastException = ex;
                secureStream?.Dispose();
                tcpClient.Dispose();
                if (attempt < 3)
                {
                    status($"Verbindung wird erneut versucht ({attempt + 1}/3)…");
                    await Task.Delay(750 * attempt);
                }
            }
        }

        string diagnosis = lastException switch
        {
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
                "Der Ziel-PC antwortet, aber TouchBridge lauscht dort nicht oder die Firewall weist den Port zurück. Am Ziel-PC „Empfangen“ aktivieren und TouchBridge für private Netzwerke zulassen.",
            SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable } =>
                "Es gibt keine Route zum Ziel. Beide PCs müssen im selben WLAN/LAN sein; Gast-WLAN oder Geräteisolation verhindern Verbindungen.",
            SocketException { SocketErrorCode: SocketError.TimedOut } or OperationCanceledException =>
                "Keine Antwort innerhalb des Zeitlimits. IP-Adresse prüfen, Empfänger starten und WLAN-Geräteisolation sowie Firewall prüfen.",
            _ =>
                "Empfänger starten und prüfen, ob beide PCs im selben privaten Netzwerk sind und die Firewall TouchBridge zulässt."
        };
        throw new IOException(
            $"Verbindung zu {address}:{RemoteSecurity.Port} fehlgeschlagen. {diagnosis} Netzwerkdetails: {lastException?.Message}",
            lastException);
    }

    public bool TrySend(object message)
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return false;
        }

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length is 0 or > RemoteSecurity.MaximumControlFrameLength || !_outgoing.Writer.TryWrite(payload))
        {
            _status("Steuerdaten konnten nicht gesendet werden; bitte Verbindung prüfen.");
            return false;
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        _outgoing.Writer.TryComplete();
        _cancellation.Cancel();
        _secureStream.Dispose();
        _tcpClient.Dispose();
        _screenFrameReceived(null);
        try
        {
            await Task.WhenAll(_writerTask, _readerTask);
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }

        _cancellation.Dispose();
    }

    private void NotifyConnectionLost(string message)
    {
        if (Interlocked.Exchange(ref _connectionLostNotified, 1) != 0)
        {
            return;
        }

        _status(message);
        ConnectionLost?.Invoke();
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (byte[] payload in _outgoing.Reader.ReadAllAsync(_cancellation.Token))
            {
                byte[] header = new byte[sizeof(int)];
                BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
                await _secureStream.WriteAsync(header, _cancellation.Token);
                await _secureStream.WriteAsync(payload, _cancellation.Token);
                await _secureStream.FlushAsync(_cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (IOException ex)
        {
            NotifyConnectionLost($"Verbindung unterbrochen: {ex.Message}");
        }
        catch (TimeoutException ex)
        {
            NotifyConnectionLost($"Verbindung wurde wegen Zeitüberschreitung beendet: {ex.Message}");
        }
        catch (AuthenticationException ex)
        {
            NotifyConnectionLost($"Sichere Verbindung beendet: {ex.Message}");
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ReadScreenLoopAsync()
    {
        try
        {
            while (!_cancellation.IsCancellationRequested)
            {
                using JsonDocument document = await RemoteSecurity.ReadFrameAsync(
                    _secureStream,
                    _cancellation.Token,
                    RemoteSecurity.MaximumEncodedScreenFrameLength);
                JsonElement frame = document.RootElement;
                if (frame.ValueKind != JsonValueKind.Object ||
                    !frame.TryGetProperty("type", out JsonElement typeElement) ||
                    typeElement.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException("Ungültiger Bildschirmrahmen.");
                }

                string? frameType = typeElement.GetString();
                if (frameType == "ping")
                {
                    TrySend(new { type = "pong" });
                    continue;
                }

                if (frameType == "screen-off")
                {
                    _screenFrameReceived(null);
                    continue;
                }

                if (frameType != "screen" ||
                    !frame.TryGetProperty("jpeg", out JsonElement jpegElement) ||
                    jpegElement.ValueKind != JsonValueKind.String)
                {
                    throw new InvalidDataException("Unbekannter Bildschirmrahmen.");
                }

                string encoded = jpegElement.GetString()!;
                if (encoded.Length > RemoteSecurity.MaximumEncodedScreenFrameLength)
                {
                    throw new InvalidDataException("Bildschirmrahmen zu groß.");
                }

                byte[] jpeg = Convert.FromBase64String(encoded);
                if (jpeg.Length == 0 || jpeg.Length > RemoteSecurity.MaximumScreenFrameLength)
                {
                    throw new InvalidDataException("Bildschirmrahmen ungültig.");
                }

                _screenFrameReceived(jpeg);
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (IOException ex)
        {
            NotifyConnectionLost($"Bildschirmverbindung beendet: {ex.Message}");
            _screenFrameReceived(null);
        }
        catch (JsonException ex)
        {
            NotifyConnectionLost($"Ungültiger Bildschirmrahmen: {ex.Message}");
            _screenFrameReceived(null);
        }
        catch (FormatException ex)
        {
            NotifyConnectionLost($"Ungültiger Bilddatenstrom: {ex.Message}");
            _screenFrameReceived(null);
        }
        catch (InvalidDataException ex)
        {
            NotifyConnectionLost($"Ungültiger Datenrahmen: {ex.Message}");
            _screenFrameReceived(null);
        }
        catch (TimeoutException)
        {
            NotifyConnectionLost($"Bildschirmverbindung wurde wegen Zeitüberschreitung beendet.");
            _screenFrameReceived(null);
        }
        catch (AuthenticationException ex)
        {
            NotifyConnectionLost($"Sichere Bildschirmverbindung beendet: {ex.Message}");
            _screenFrameReceived(null);
        }
        catch (ObjectDisposedException)
        {
            _screenFrameReceived(null);
        }
    }
}

internal sealed class RemoteReceiver
{
    private readonly X509Certificate2 _certificate;
    private readonly string _pairingCode;
    private readonly Func<string, Task<bool>> _approveConnection;
    private readonly Func<bool> _isScreenSharingEnabled;
    private readonly Action _screenSessionEnded;
    private readonly Action<string> _status;
    private readonly CancellationTokenSource _cancellation = new();
    private TcpListener? _listener;
    private Task? _acceptTask;

    public RemoteReceiver(
        X509Certificate2 certificate,
        string pairingCode,
        Func<string, Task<bool>> approveConnection,
        Func<bool> isScreenSharingEnabled,
        Action screenSessionEnded,
        Action<string> status)
    {
        _certificate = certificate;
        _pairingCode = pairingCode;
        _approveConnection = approveConnection;
        _isScreenSharingEnabled = isScreenSharingEnabled;
        _screenSessionEnded = screenSessionEnded;
        _status = status;
    }

    public void Start()
    {
        if (_listener is not null)
        {
            throw new InvalidOperationException("Der Empfänger läuft bereits.");
        }

        _listener = new TcpListener(IPAddress.Any, RemoteSecurity.Port);
        _listener.Start();
        _acceptTask = AcceptLoopAsync(_cancellation.Token);
    }

    public async Task StopAsync()
    {
        _cancellation.Cancel();
        _listener?.Stop();
        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask;
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        _listener = null;
        _cancellation.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _listener is not null)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException ex)
            {
                _status($"Netzwerkempfänger wurde unterbrochen: {ex.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                continue;
            }

            if (client is null)
            {
                continue;
            }

            using (client)
            {
                IPAddress? remoteAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (remoteAddress is null || !RemoteSecurity.IsPrivateAddress(remoteAddress))
                {
                    _status("Verbindung von einer nicht zugelassenen Netzwerkadresse blockiert.");
                    continue;
                }

                try
                {
                    await HandleClientAsync(client, remoteAddress, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (IOException ex)
                {
                    _status($"Verbindung beendet: {ex.Message}");
                }
                catch (AuthenticationException ex)
                {
                    _status($"Verbindung abgelehnt: {ex.Message}");
                }
                catch (Win32Exception ex)
                {
                    _status($"Windows hat eine Eingabe abgelehnt: {ex.Message}");
                }
                catch (JsonException ex)
                {
                    _status($"Ungültige Nachricht empfangen: {ex.Message}");
                }
                catch (InvalidOperationException ex)
                {
                    _status($"Verbindung konnte nicht bestätigt werden: {ex.Message}");
                }
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, IPAddress remoteAddress, CancellationToken cancellationToken)
    {
        client.NoDelay = true;
        client.ReceiveTimeout = 15_000;
        client.SendTimeout = 15_000;
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        using var handshakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeCancellation.CancelAfter(TimeSpan.FromSeconds(15));
        using var secureStream = new SslStream(client.GetStream(), false);
        await secureStream.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificate = _certificate,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificateRequired = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            },
            handshakeCancellation.Token);

        using JsonDocument pairRequest = await RemoteSecurity.ReadFrameAsync(secureStream, handshakeCancellation.Token);
        JsonElement pair = pairRequest.RootElement;
        bool validPairRequest = pair.ValueKind == JsonValueKind.Object &&
                                pair.TryGetProperty("type", out JsonElement type) &&
                                type.ValueKind == JsonValueKind.String &&
                                type.GetString() == "pair" &&
                                pair.TryGetProperty("code", out JsonElement codeElement) &&
                                codeElement.ValueKind == JsonValueKind.String &&
                                FixedTimeCodeEquals(_pairingCode, codeElement.GetString());
        if (!validPairRequest)
        {
            await RemoteSecurity.WriteFrameAsync(
                secureStream,
                new { ok = false, reason = "Code ungültig." },
                cancellationToken);
            throw new AuthenticationException("Ungültiger Verbindungscode.");
        }

        string endpoint = $"{remoteAddress}:{RemoteSecurity.Port}";
        _status($"Verbindungsanfrage von {remoteAddress} wartet auf Freigabe.");
        bool approved = await _approveConnection(endpoint);
        await RemoteSecurity.WriteFrameAsync(
            secureStream,
            new { ok = approved, reason = approved ? string.Empty : "Am Empfänger abgelehnt." },
            cancellationToken);
        if (!approved)
        {
            _status("Verbindungsanfrage abgelehnt.");
            return;
        }

        _status($"Gesteuert durch {remoteAddress}.");
        try
        {
            await RemoteSecurity.WriteFrameAsync(secureStream, new { type = "screen-off" }, cancellationToken);
            using var sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task inputTask = ReadInputLoopAsync(secureStream, sessionCancellation.Token);
            Task screenTask = WriteScreenLoopAsync(secureStream, sessionCancellation.Token);
            await Task.WhenAny(inputTask, screenTask);
            sessionCancellation.Cancel();
            await Task.WhenAll(inputTask, screenTask);
        }
        finally
        {
            RemoteInputInjector.ReleaseAll();
            _screenSessionEnded();
            _status("Steuerverbindung geschlossen.");
        }
    }

    private async Task ReadInputLoopAsync(Stream stream, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using JsonDocument message = await RemoteSecurity.ReadFrameAsync(stream, cancellationToken);
            if (message.RootElement.ValueKind == JsonValueKind.Object &&
                message.RootElement.TryGetProperty("type", out JsonElement heartbeatType) &&
                heartbeatType.ValueKind == JsonValueKind.String &&
                heartbeatType.GetString() is "ping" or "pong")
            {
                continue;
            }

            if (!RemoteInputInjector.TryExecute(message.RootElement, out string? error))
            {
                _status($"Ungültiger Steuerbefehl: {error}");
                throw new InvalidDataException(error);
            }
        }
    }

    private async Task WriteScreenLoopAsync(Stream stream, CancellationToken cancellationToken)
    {
        bool wasSharing = false;
        long lastHeartbeat = Environment.TickCount64;
        while (!cancellationToken.IsCancellationRequested)
        {
            if (Environment.TickCount64 - lastHeartbeat >= 5_000)
            {
                await RemoteSecurity.WriteFrameAsync(
                    stream,
                    new { type = "ping" },
                    cancellationToken,
                    RemoteSecurity.MaximumScreenFrameLength);
                lastHeartbeat = Environment.TickCount64;
            }

            bool sharing = _isScreenSharingEnabled();
            if (!sharing)
            {
                if (wasSharing)
                {
                    await RemoteSecurity.WriteFrameAsync(
                        stream,
                        new { type = "screen-off" },
                        cancellationToken,
                        RemoteSecurity.MaximumScreenFrameLength);
                    wasSharing = false;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(180), cancellationToken);
                continue;
            }

            try
            {
                byte[] jpeg = await Task.Run(ScreenCapture.CaptureJpeg, cancellationToken);
                if (!_isScreenSharingEnabled())
                {
                    continue;
                }

                string encoded = Convert.ToBase64String(jpeg);
                await RemoteSecurity.WriteFrameAsync(
                    stream,
                    new { type = "screen", jpeg = encoded },
                    cancellationToken,
                    RemoteSecurity.MaximumEncodedScreenFrameLength);
                wasSharing = true;
                await Task.Delay(TimeSpan.FromMilliseconds(160), cancellationToken);
            }
            catch (Win32Exception ex)
            {
                _status($"Bildschirmfreigabe fehlgeschlagen: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                _status($"Bildschirmfreigabe fehlgeschlagen: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static bool FixedTimeCodeEquals(string expected, string? provided)
    {
        if (provided is null ||
            provided.Length != expected.Length ||
            expected.Length != 6 ||
            expected.Any(character => character is < '0' or > '9') ||
            provided.Any(character => character is < '0' or > '9'))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.ASCII.GetBytes(expected),
            System.Text.Encoding.ASCII.GetBytes(provided));
    }
}
