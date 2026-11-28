using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Hive.Agent;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Domain.Power;
using Hive.Infrastructure.Sqlite;
using Hive.Windows.Ipc;
using Hive.Windows.Power;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Hive.Windows.Tests;

public sealed class PowerWakeOnLanWindowsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public PowerWakeOnLanWindowsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "CordonHiveWakeOnLanTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "agent-wol-test.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_WhenDisabled_FailsWithWakeRelayDisabledAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(relayId, privateKeyPem, publicKeyPem, now);

        var result = await executor.ExecuteAsync(
            relayEnabled: false,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("wake_relay_disabled", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_TamperedPermit_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var signed = CreateSignedPermit(relayId, privateKeyPem, publicKeyPem, now);
        var tampered = signed with { TargetMacAddress = "AA:BB:CC:DD:EE:02" };

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: tampered,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("permit_invalid_signature", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_ExpiredPermit_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var issuedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var permit = CreateSignedPermit(
            relayId,
            privateKeyPem,
            publicKeyPem,
            issuedAt,
            expiresAtUtc: issuedAt.AddMinutes(5));

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: DateTimeOffset.UtcNow);

        Assert.False(result.Sent);
        Assert.Equal("permit_expired", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_WrongRelayPermit_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var permitRelayId = Guid.NewGuid();
        var localRelayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(permitRelayId, privateKeyPem, publicKeyPem, now);

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: localRelayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("permit_wrong_relay", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_UnallowedLocalSubnet_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(relayId, privateKeyPem, publicKeyPem, now, subnetCidr: "192.168.50.0/24", broadcastIp: "192.168.50.255");

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["10.10.20.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("relay_subnet_not_locally_allowed", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_AndTransport_RejectGlobalBroadcast255()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(
            relayId,
            privateKeyPem,
            publicKeyPem,
            now,
            subnetCidr: "192.168.50.0/24",
            broadcastIp: "255.255.255.255");

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("global_broadcast_disallowed", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);

        var windowsTransport = new WindowsUdpBroadcastTransport();
        var validPacket = WakeNetworkValidator.BuildMagicPacket([0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0x01]);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            windowsTransport.SendAsync(validPacket, "255.255.255.255", 9));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            windowsTransport.SendAsync(validPacket, "8.8.8.255", 9));
    }

    [Fact]
    public async Task V29_WakeOnLanRelayExecutor_MulticastMac_IsRejectedAndSendsNothing()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(
            relayId,
            privateKeyPem,
            publicKeyPem,
            now,
            macAddress: "01:00:5E:00:00:01");

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: ["192.168.50.0/24"],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.False(result.Sent);
        Assert.Equal("permit_mac_invalid", result.ReasonCode);
        Assert.Equal(0, result.BytesSent);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task FR18_WakeOnLanRelayExecutor_ValidPermit_SendsExact102ByteMagicPacketToDirectedBroadcastAndPort()
    {
        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var relayId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(
            relayId,
            privateKeyPem,
            publicKeyPem,
            now,
            macAddress: "00-11-22-33-44-55",
            subnetCidr: "10.20.30.0/24",
            broadcastIp: "10.20.30.255",
            udpPort: 9);

        var result = await executor.ExecuteAsync(
            relayEnabled: true,
            allowedSubnets: [" 10.20.30.0/24 "],
            localRelayDeviceId: relayId,
            permit: permit,
            signingPublicKeyPem: publicKeyPem,
            utcNow: now);

        Assert.True(result.Sent);
        Assert.Equal("magic_packet_sent", result.ReasonCode);
        Assert.Equal(102, result.BytesSent);

        var sent = Assert.Single(transport.SentPackets);
        Assert.Equal("10.20.30.255", sent.BroadcastIpAddress);
        Assert.Equal(9, sent.UdpPort);
        AssertMagicPacketBytes(sent.Packet, [0x00, 0x11, 0x22, 0x33, 0x44, 0x55]);
    }

    [Fact]
    public async Task FR18_WakeRelayWorker_DisabledByDefault_MakesZeroHttpAndZeroUdpCalls()
    {
        await using var store = AgentLocalStore.FromFilePath(_dbPath, maxQueueItems: 20);
        await store.InitializeAsync();
        var relayId = Guid.NewGuid();
        await SeedActiveDeviceAsync(store, relayId);

        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var permit = CreateSignedPermit(relayId, privateKeyPem, publicKeyPem, DateTimeOffset.UtcNow);

        using var server = new LoopbackWakeServer(
            new AgentWakePermitsResponse(DateTimeOffset.UtcNow, publicKeyPem, [permit]));
        var options = Options.Create(new AgentOptions
        {
            ApiBaseUrl = server.BaseUrl,
            AllowedWakeRelaySubnets = ["192.168.50.0/24"]
            // EnableWakeRelay intentionally left at default (false)
        });
        Assert.False(options.Value.EnableWakeRelay);

        using var httpClientFactory = new AgentHttpClientFactory(options, NullLogger<AgentHttpClientFactory>.Instance);
        var worker = new WakeRelayWorker(
            store,
            executor,
            httpClientFactory,
            options,
            NullLogger<WakeRelayWorker>.Instance);

        await worker.RunOnceAsync(CancellationToken.None);
        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);

        Assert.Empty(server.Requests);
        Assert.Empty(transport.SentPackets);
    }

    [Fact]
    public async Task FR18_WakeRelayWorker_Enabled_PollsPermitDispatches102BytePacketAndReportsSentAttempt()
    {
        await using var store = AgentLocalStore.FromFilePath(_dbPath, maxQueueItems: 20);
        await store.InitializeAsync();
        var relayId = Guid.NewGuid();
        await SeedActiveDeviceAsync(store, relayId);

        var transport = new FakeUdpBroadcastTransport();
        var executor = new WakeOnLanRelayExecutor(transport);
        var (privateKeyPem, publicKeyPem, _) = WakePermitCrypto.CreateSigningKeyPair();
        var now = DateTimeOffset.UtcNow;
        var permit = CreateSignedPermit(
            relayId,
            privateKeyPem,
            publicKeyPem,
            now,
            macAddress: "AA:BB:CC:DD:EE:FF",
            subnetCidr: "192.168.50.0/24",
            broadcastIp: "192.168.50.255",
            udpPort: 9);

        using var server = new LoopbackWakeServer(
            new AgentWakePermitsResponse(now, publicKeyPem, [permit]));
        var options = Options.Create(new AgentOptions
        {
            ApiBaseUrl = server.BaseUrl,
            EnableWakeRelay = true,
            WakeRelayPollIntervalSeconds = 15,
            AllowedWakeRelaySubnets = ["192.168.50.0/24"]
        });
        using var httpClientFactory = new AgentHttpClientFactory(options, NullLogger<AgentHttpClientFactory>.Instance);
        var worker = new WakeRelayWorker(
            store,
            executor,
            httpClientFactory,
            options,
            NullLogger<WakeRelayWorker>.Instance);

        await worker.RunOnceAsync(CancellationToken.None);

        var sent = Assert.Single(transport.SentPackets);
        Assert.Equal("192.168.50.255", sent.BroadcastIpAddress);
        Assert.Equal(9, sent.UdpPort);
        AssertMagicPacketBytes(sent.Packet, [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF]);

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("GET", server.Requests[0].Method);
        Assert.Equal("/api/v1/agent/wake-permits", server.Requests[0].Path);

        Assert.Equal("POST", server.Requests[1].Method);
        Assert.Equal($"/api/v1/agent/wake/{permit.WakeRequestId:D}/attempt", server.Requests[1].Path);
        var reported = JsonSerializer.Deserialize<ReportWakeAttemptRequest>(
            server.Requests[1].Body,
            NamedPipeFraming.SerializerOptions);
        Assert.NotNull(reported);
        Assert.Equal(permit.PermitId, reported!.PermitId);
        Assert.Equal("Sent", reported.Outcome);
    }

    private static WakeRelayPermitDto CreateSignedPermit(
        Guid relayDeviceId,
        string privateKeyPem,
        string publicKeyPem,
        DateTimeOffset issuedAtUtc,
        DateTimeOffset? expiresAtUtc = null,
        string macAddress = "AA:BB:CC:DD:EE:01",
        string subnetCidr = "192.168.50.0/24",
        string broadcastIp = "192.168.50.255",
        int udpPort = 9)
    {
        var unsigned = new WakeRelayPermitDto(
            PermitId: Guid.NewGuid(),
            WakeRequestId: Guid.NewGuid(),
            RelayDeviceId: relayDeviceId,
            TargetDeviceId: Guid.NewGuid(),
            TargetMacAddress: macAddress,
            ApprovedSubnetCidr: subnetCidr,
            ApprovedBroadcastAddress: broadcastIp,
            UdpPort: udpPort,
            IssuedAtUtc: issuedAtUtc,
            ExpiresAtUtc: expiresAtUtc ?? issuedAtUtc.AddMinutes(5),
            SignatureBase64: string.Empty,
            KeyId: string.Empty);

        return WakePermitCrypto.Sign(unsigned, privateKeyPem, publicKeyPem);
    }

    private static void AssertMagicPacketBytes(byte[] packet, byte[] expectedMac)
    {
        Assert.Equal(102, packet.Length);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(0xFF, packet[i]);
        }

        for (var rep = 0; rep < 16; rep++)
        {
            var offset = 6 + (rep * 6);
            for (var b = 0; b < 6; b++)
            {
                Assert.Equal(expectedMac[b], packet[offset + b]);
            }
        }
    }

    private static Task SeedActiveDeviceAsync(IAgentLocalStore store, Guid deviceId) =>
        store.SaveDeviceStateAsync(new AgentDeviceState(
            DeviceId: deviceId,
            SiteId: "lab-01",
            CertificateThumbprint: null,
            EnrollmentState: EnrollmentState.Active.ToString(),
            PolicyRevision: 1,
            LastHeartbeatUtc: DateTimeOffset.UtcNow,
            ProtectedModeActive: false,
            UpdatedAtUtc: DateTimeOffset.UtcNow));

    private sealed class FakeUdpBroadcastTransport : IUdpBroadcastTransport
    {
        public List<(byte[] Packet, string BroadcastIpAddress, int UdpPort)> SentPackets { get; } = [];

        public Task SendAsync(byte[] packet, string broadcastIpAddress, int udpPort, CancellationToken cancellationToken = default)
        {
            SentPackets.Add(([.. packet], broadcastIpAddress, udpPort));
            return Task.CompletedTask;
        }
    }

    private sealed class LoopbackWakeServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly AgentWakePermitsResponse _permitsResponse;
        private readonly List<(string Method, string Path, string Body)> _requests = [];
        private readonly object _lock = new();

        public LoopbackWakeServer(AgentWakePermitsResponse permitsResponse)
        {
            _permitsResponse = permitsResponse;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}";
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public string BaseUrl { get; }

        public IReadOnlyList<(string Method, string Path, string Body)> Requests
        {
            get { lock (_lock) { return _requests.ToArray(); } }
        }

        private async Task AcceptLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var headers = await ReadHeadersAsync(stream, cancellationToken).ConfigureAwait(false);
                if (headers is null)
                {
                    return;
                }

                var lines = headers.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var requestLineParts = lines[0].Split(' ');
                var method = requestLineParts[0];
                var path = requestLineParts[1];

                var contentLength = 0;
                var isChunked = false;
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        var headerName = line[..colon].Trim();
                        var headerValue = line[(colon + 1)..].Trim();
                        if (headerName.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(headerValue, out var parsedLength))
                        {
                            contentLength = parsedLength;
                        }
                        else if (headerName.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                            headerValue.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                        {
                            isChunked = true;
                        }
                    }
                }

                byte[] bodyBytes;
                if (isChunked)
                {
                    bodyBytes = await ReadChunkedBodyAsync(stream, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    bodyBytes = new byte[contentLength];
                    if (contentLength > 0)
                    {
                        await stream.ReadExactlyAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
                    }
                }

                var body = Encoding.UTF8.GetString(bodyBytes);
                lock (_lock)
                {
                    _requests.Add((method, path, body));
                }

                var responseBody = string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase)
                    ? JsonSerializer.SerializeToUtf8Bytes(_permitsResponse, NamedPipeFraming.SerializerOptions)
                    : Encoding.UTF8.GetBytes("{}");

                var responseHeader = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: application/json\r\n" +
                    $"Content-Length: {responseBody.Length}\r\n" +
                    "Connection: close\r\n\r\n");

                await stream.WriteAsync(responseHeader, cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(responseBody, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task<byte[]> ReadChunkedBodyAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            using var ms = new MemoryStream();
            while (true)
            {
                var sizeLine = await ReadLineAsciiAsync(stream, cancellationToken).ConfigureAwait(false);
                if (sizeLine is null)
                {
                    break;
                }

                var semi = sizeLine.IndexOf(';');
                var hexPart = semi >= 0 ? sizeLine[..semi] : sizeLine;
                var chunkSize = Convert.ToInt32(hexPart.Trim(), 16);
                if (chunkSize == 0)
                {
                    _ = await ReadLineAsciiAsync(stream, cancellationToken).ConfigureAwait(false);
                    break;
                }

                var chunk = new byte[chunkSize];
                await stream.ReadExactlyAsync(chunk, cancellationToken).ConfigureAwait(false);
                ms.Write(chunk, 0, chunk.Length);
                var crlf = new byte[2];
                await stream.ReadExactlyAsync(crlf, cancellationToken).ConfigureAwait(false);
            }

            return ms.ToArray();
        }

        private static async Task<string?> ReadLineAsciiAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var buffer = new List<byte>(64);
            var singleByte = new byte[1];
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(singleByte, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                if (singleByte[0] == '\n')
                {
                    if (buffer.Count > 0 && buffer[^1] == '\r')
                    {
                        buffer.RemoveAt(buffer.Count - 1);
                    }

                    return Encoding.ASCII.GetString(buffer.ToArray());
                }

                buffer.Add(singleByte[0]);
            }

            return null;
        }

        private static async Task<string?> ReadHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var buffer = new List<byte>(1024);
            var singleByte = new byte[1];
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(singleByte, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                buffer.Add(singleByte[0]);
                var count = buffer.Count;
                if (count >= 4 &&
                    buffer[count - 4] == '\r' &&
                    buffer[count - 3] == '\n' &&
                    buffer[count - 2] == '\r' &&
                    buffer[count - 1] == '\n')
                {
                    return Encoding.ASCII.GetString(buffer.ToArray());
                }
            }

            return null;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                _acceptLoop.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // Ignore shutdown races.
            }

            _cts.Dispose();
        }
    }
}
