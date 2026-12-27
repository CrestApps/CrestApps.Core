using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CrestApps.Core.AI.Exceptions;
using CrestApps.Core.AI.FileSources.FileTransfer;
using CrestApps.Core.AI.Ftp;
using CrestApps.Core.AI.Ftp.Handlers;
using CrestApps.Core.AI.Ftp.Models;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Sftp;
using CrestApps.Core.AI.Sftp.Handlers;
using CrestApps.Core.AI.Sftp.Models;
using CrestApps.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace CrestApps.Core.Tests.Framework.AI.FileTransfer;

public sealed class RemoteFileEgressPolicyTests
{
    // Names under .invalid never resolve, so a test only reaches its listener when the client used the address the
    // policy returned instead of looking the name up itself.
    private const string ServerHost = "files.example.invalid";

    private const string ProxyHost = "proxy.example.invalid";

    // Nothing listens on 127.0.0.2, so a connection to it is refused and the client has to move on to the next address.
    private static readonly IPAddress _deadAddress = IPAddress.Parse("127.0.0.2");

    private static readonly TimeSpan _acceptTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DefaultPolicy_ReturnsAnAddressAsItIsGiven()
    {
        var addresses = await new DefaultRemoteFileEgressPolicy().ResolveAsync("10.1.2.3", 21, TestContext.Current.CancellationToken);

        Assert.Equal([IPAddress.Parse("10.1.2.3")], addresses);
    }

    [Fact]
    public async Task DefaultPolicy_ResolvesAHostName()
    {
        var addresses = await new DefaultRemoteFileEgressPolicy().ResolveAsync("localhost", 21, TestContext.Current.CancellationToken);

        Assert.NotEmpty(addresses);
        Assert.All(addresses, address => Assert.True(IPAddress.IsLoopback(address)));
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("100.128.0.1", true)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("::ffff:169.254.169.254", false)]
    public void PublicPolicy_AllowsOnlyPublicAddresses(string address, bool isPublic)
    {
        Assert.Equal(isPublic, PublicRemoteFileEgressPolicy.IsPublic(IPAddress.Parse(address)));
    }

    [Fact]
    public async Task PublicPolicy_RefusesAHostWithoutAPublicAddress()
    {
        await Assert.ThrowsAsync<RemoteFileEgressDeniedException>(() => new PublicRemoteFileEgressPolicy().ResolveAsync("127.0.0.1", 21, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PublicPolicy_ReturnsAnIPv4MappedAddressAsIPv4()
    {
        var addresses = await new PublicRemoteFileEgressPolicy().ResolveAsync("::ffff:8.8.8.8", 21, TestContext.Current.CancellationToken);

        Assert.Equal([IPAddress.Parse("8.8.8.8")], addresses);
    }

    [Theory]
    [InlineData(ServerHost)]
    [InlineData("ftp://" + ServerHost)]
    [InlineData(ServerHost + "/")]
    public async Task FtpFactory_ConnectsToTheAddressThePolicyReturned(string storedHost)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = StartListener();
        var port = GetPort(listener);
        var policy = new LoopbackEgressPolicy();
        var factory = CreateFtpFactory(policy);
        var source = new FileSource { ItemId = "source-1" };
        source.Put(new FtpConnectionMetadata { Host = storedHost, Port = port, ConnectTimeout = 5, ReadTimeout = 5 });

        var connecting = Task.Run(() => factory.CreateAsync(source, cancellationToken), cancellationToken);

        using (await AcceptAsync(listener, cancellationToken))
        {
        }

        await Record.ExceptionAsync(() => connecting);

        // FluentFTP removes the "ftp://" prefix and the trailing "/", so the policy is asked about the plain name.
        Assert.Equal([(ServerHost, port)], policy.Requests);
    }

    [Fact]
    public async Task FtpFactory_TriesTheNextAddressWhenOneDoesNotAnswer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = StartListener();
        var factory = CreateFtpFactory(new LoopbackEgressPolicy(_deadAddress, IPAddress.Loopback));
        var source = new FileSource { ItemId = "source-1" };
        source.Put(new FtpConnectionMetadata { Host = ServerHost, Port = GetPort(listener), ConnectTimeout = 5, ReadTimeout = 5 });

        var connecting = Task.Run(() => factory.CreateAsync(source, cancellationToken), cancellationToken);

        using (await AcceptAsync(listener, cancellationToken))
        {
        }

        await Record.ExceptionAsync(() => connecting);
    }

    [Fact]
    public async Task FtpFactory_DoesNotConnectWhenThePolicyRefuses()
    {
        using var listener = StartListener();
        var factory = CreateFtpFactory(new RefusingEgressPolicy());
        var source = new FileSource { ItemId = "source-1" };
        source.Put(new FtpConnectionMetadata { Host = "127.0.0.1", Port = GetPort(listener), ConnectTimeout = 5 });

        var exception = await Assert.ThrowsAsync<RemoteFileEgressDeniedException>(() => factory.CreateAsync(source, TestContext.Current.CancellationToken));

        Assert.Equal(RefusingEgressPolicy.Message, exception.Message);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task FtpFactory_ChecksTheCertificateAgainstTheHostNameWhileConnectingToTheAddress()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = StartListener();
        using var certificate = CreateCertificate(ServerHost);
        var factory = new FtpRemoteFileClientFactory(
            new DataProtectionCredentialReader(new EphemeralDataProtectionProvider()),
            Options.Create(new FtpOptions { AllowAnyCertificate = true }),
            new LoopbackEgressPolicy(),
            NullLogger<FtpRemoteFileClientFactory>.Instance);
        var source = new FileSource { ItemId = "source-1" };
        source.Put(new FtpConnectionMetadata
        {
            Host = ServerHost,
            Port = GetPort(listener),
            EncryptionMode = "Explicit",
            ValidateAnyCertificate = true,
            ConnectTimeout = 5,
            ReadTimeout = 5,
        });

        var connecting = Task.Run(() => factory.CreateAsync(source, cancellationToken), cancellationToken);

        string serverName;

        using (var client = await AcceptAsync(listener, cancellationToken))
        {
            serverName = await ReadTlsServerNameAsync(client, certificate, cancellationToken);
        }

        await Record.ExceptionAsync(() => connecting);

        // TLS sends no server name for an IP address, so this only passes when TLS was given the host name although the
        // socket was opened to the address.
        Assert.Equal(ServerHost, serverName);
    }

    [Fact]
    public async Task FtpResourceHandler_ConnectsToTheAddressThePolicyReturned()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = StartListener();
        var port = GetPort(listener);
        var policy = new LoopbackEgressPolicy();
        var handler = CreateFtpHandler(policy);
        var resource = CreateResource(new FtpConnectionMetadata { Host = ServerHost, Port = port, ConnectTimeout = 5, ReadTimeout = 5 });

        var reading = Task.Run(() => handler.ReadAsync(resource, new Dictionary<string, string> { ["path"] = "file.txt" }, cancellationToken), cancellationToken);

        using (await AcceptAsync(listener, cancellationToken))
        {
        }

        await Record.ExceptionAsync(() => reading);

        Assert.Equal([(ServerHost, port)], policy.Requests);
    }

    [Fact]
    public async Task ResourceHandlers_ReportARefusedConnectionAsTheirResult()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var variables = new Dictionary<string, string> { ["path"] = "file.txt" };

        var ftpResult = await CreateFtpHandler(new RefusingEgressPolicy())
            .ReadAsync(CreateResource(new FtpConnectionMetadata { Host = ServerHost, Port = 21 }), variables, cancellationToken);
        var sftpResult = await new SftpResourceTypeHandler(new DataProtectionCredentialReader(new EphemeralDataProtectionProvider()), new RefusingEgressPolicy(), NullLogger<SftpResourceTypeHandler>.Instance)
            .ReadAsync(CreateResource(CreateSftpMetadata(22)), variables, cancellationToken);

        // The policy's own message can name internal addresses, so the model only reads that the connection is refused.
        Assert.Equal("This application does not allow FTP connections to this server.", Assert.IsType<TextResourceContents>(Assert.Single(ftpResult.Contents)).Text);
        Assert.Equal("This application does not allow SFTP connections to this server.", Assert.IsType<TextResourceContents>(Assert.Single(sftpResult.Contents)).Text);
    }

    [Theory]
    [InlineData("PASV")]
    [InlineData("EPSV")]
    public async Task FtpDataConnection_StaysOnTheCheckedAddressWhateverTheServerAnswers(string dataConnectionType)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var control = StartListener();
        using var data = StartListener();
        var factory = CreateFtpFactory(new LoopbackEgressPolicy());
        var source = new FileSource { ItemId = "source-1" };
        source.Put(new FtpConnectionMetadata { Host = ServerHost, Port = GetPort(control), DataConnectionType = dataConnectionType, ConnectTimeout = 5, ReadTimeout = 5 });

        var server = ServeOneListingAsync(control, data, cancellationToken);

        await using (var client = await factory.CreateAsync(source, cancellationToken))
        {
            await client.ListAsync("/", false, 0, cancellationToken);
        }

        Assert.True(await server);
    }

    [Fact]
    public async Task SftpFactory_ConnectsToTheAddressThePolicyReturned()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = StartListener();
        var port = GetPort(listener);
        var policy = new LoopbackEgressPolicy();
        var factory = CreateSftpFactory(policy);
        var source = new FileSource { ItemId = "source-1" };
        source.Put(CreateSftpMetadata(port));

        var connecting = Task.Run(() => factory.CreateAsync(source, cancellationToken), cancellationToken);

        using (await AcceptAsync(listener, cancellationToken))
        {
        }

        await Record.ExceptionAsync(() => connecting);

        Assert.Equal([(ServerHost, port)], policy.Requests);
    }

    [Fact]
    public async Task SftpFactory_TriesTheNextAddressWhenOneDoesNotAnswer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = StartListener();
        var factory = CreateSftpFactory(new LoopbackEgressPolicy(_deadAddress, IPAddress.Loopback));
        var source = new FileSource { ItemId = "source-1" };
        source.Put(CreateSftpMetadata(GetPort(listener)));

        var connecting = Task.Run(() => factory.CreateAsync(source, cancellationToken), cancellationToken);

        using (await AcceptAsync(listener, cancellationToken))
        {
        }

        await Record.ExceptionAsync(() => connecting);
    }

    [Fact]
    public async Task SftpResourceHandler_ConnectsToTheAddressThePolicyReturned()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = StartListener();
        var port = GetPort(listener);
        var policy = new LoopbackEgressPolicy();
        var handler = new SftpResourceTypeHandler(new DataProtectionCredentialReader(new EphemeralDataProtectionProvider()), policy, NullLogger<SftpResourceTypeHandler>.Instance);
        var resource = CreateResource(CreateSftpMetadata(port));

        var reading = Task.Run(() => handler.ReadAsync(resource, new Dictionary<string, string> { ["path"] = "file.txt" }, cancellationToken), cancellationToken);

        using (await AcceptAsync(listener, cancellationToken))
        {
        }

        await Record.ExceptionAsync(() => reading);

        Assert.Equal([(ServerHost, port)], policy.Requests);
    }

    [Theory]
    [InlineData("127.0.0.1", "CONNECT 127.0.0.1:2222 HTTP/1.0")]
    [InlineData("::1", "CONNECT [::1]:2222 HTTP/1.0")]
    public async Task SftpFactory_ConnectsThroughTheProxyAndAsksItForTheCheckedServerAddress(string serverAddress, string expectedRequest)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var proxy = StartListener();
        var proxyPort = GetPort(proxy);
        var policy = new LoopbackEgressPolicy(IPAddress.Parse(serverAddress));
        var source = CreateProxiedSftpSource("Http", proxyPort);

        var connecting = Task.Run(() => CreateSftpFactory(policy).CreateAsync(source, cancellationToken), cancellationToken);

        string request;

        using (var accepted = await AcceptAsync(proxy, cancellationToken))
        {
            using var reader = new StreamReader(accepted.GetStream(), Encoding.ASCII);
            request = await reader.ReadLineAsync(cancellationToken);
        }

        await Record.ExceptionAsync(() => connecting);

        Assert.Equal(expectedRequest, request);
        Assert.Equal([(ProxyHost, proxyPort), (ServerHost, 2222)], policy.Requests);
    }

    [Fact]
    public async Task SftpFactory_GivesASocks4ProxyOnlyAnIPv4Address()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var proxy = StartListener();
        var policy = new LoopbackEgressPolicy(IPAddress.IPv6Loopback, IPAddress.Loopback);
        var source = CreateProxiedSftpSource("Socks4", GetPort(proxy));

        var connecting = Task.Run(() => CreateSftpFactory(policy).CreateAsync(source, cancellationToken), cancellationToken);

        // A SOCKS4 request is the version, the command, the port and then the four bytes of the IPv4 address.
        var request = new byte[8];

        using (var accepted = await AcceptAsync(proxy, cancellationToken))
        {
            await accepted.GetStream().ReadExactlyAsync(request, cancellationToken);
        }

        await Record.ExceptionAsync(() => connecting);

        Assert.Equal(IPAddress.Loopback.GetAddressBytes(), request[4..]);
    }

    [Fact]
    public async Task SftpFactory_RefusesASocks4ProxyForAServerWithoutAnIPv4Address()
    {
        var source = CreateProxiedSftpSource("Socks4", 1080);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateSftpFactory(new LoopbackEgressPolicy(IPAddress.IPv6Loopback)).CreateAsync(source, TestContext.Current.CancellationToken));

        Assert.Equal(SftpConnector.Socks4NeedsIPv4Message, exception.Message);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(ProxyHost, null)]
    [InlineData(null, 3128)]
    [InlineData(ProxyHost, 0)]
    [InlineData(ProxyHost, 65536)]
    public async Task SftpFactory_RefusesAProxyWithoutAHostAndAValidPort(string proxyHost, int? proxyPort)
    {
        var policy = new LoopbackEgressPolicy();
        var metadata = CreateSftpMetadata(2222);
        metadata.ProxyType = "Socks5";
        metadata.ProxyHost = proxyHost;
        metadata.ProxyPort = proxyPort;
        var source = new FileSource { ItemId = "source-1" };
        source.Put(metadata);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateSftpFactory(policy).CreateAsync(source, TestContext.Current.CancellationToken));

        Assert.Equal(SftpConnector.MissingProxyHostOrPortMessage, exception.Message);
        Assert.Empty(policy.Requests);
    }

    [Fact]
    public async Task SftpFactory_RefusesAnUnknownProxyType()
    {
        var policy = new LoopbackEgressPolicy();
        var source = CreateProxiedSftpSource("socks5h", 1080);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateSftpFactory(policy).CreateAsync(source, TestContext.Current.CancellationToken));

        Assert.Equal(SftpConnector.UnknownProxyTypeMessage, exception.Message);
        Assert.Empty(policy.Requests);
    }

    [Theory]
    [InlineData("Socks5", SftpConnector.MissingProxyHostOrPortMessage)]
    [InlineData("socks5h", SftpConnector.UnknownProxyTypeMessage)]
    public async Task SftpResourceHandler_ReportsAProxyItCannotUseAsItsResult(string proxyType, string expectedMessage)
    {
        var policy = new LoopbackEgressPolicy();
        var handler = new SftpResourceTypeHandler(new DataProtectionCredentialReader(new EphemeralDataProtectionProvider()), policy, NullLogger<SftpResourceTypeHandler>.Instance);
        var metadata = CreateSftpMetadata(2222);
        metadata.ProxyType = proxyType;
        var resource = CreateResource(metadata);

        var result = await handler.ReadAsync(resource, new Dictionary<string, string> { ["path"] = "file.txt" }, TestContext.Current.CancellationToken);

        var content = Assert.IsType<TextResourceContents>(Assert.Single(result.Contents));
        Assert.Equal(expectedMessage, content.Text);
        Assert.Empty(policy.Requests);
    }

    // Answers just enough FTP for FluentFTP to log in and list a folder. Every passive answer names 169.254.169.254, the
    // cloud metadata address, as the place for the data connection, so the data listener only sees a connection when the
    // client ignored that and stayed on the address it connected to.
    private static async Task<bool> ServeOneListingAsync(TcpListener control, TcpListener data, CancellationToken cancellationToken)
    {
        var dataPort = GetPort(data);
        var passiveAddress = $"169,254,169,254,{dataPort / 256},{dataPort % 256}";
        var dataConnectionReceived = false;

        using var client = await AcceptAsync(control, cancellationToken);
        using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
        using var writer = new StreamWriter(client.GetStream(), Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };

        await writer.WriteLineAsync("220 Ready");

        string line;

        while ((line = await reader.ReadLineAsync(cancellationToken)) != null)
        {
            var command = line.Split(' ')[0].ToUpperInvariant();

            if (command == "QUIT")
            {
                await writer.WriteLineAsync("221 Bye");

                break;
            }

            if (command == "LIST" || command == "MLSD" || command == "NLST")
            {
                await writer.WriteLineAsync("150 Sending the listing");

                using (await AcceptAsync(data, cancellationToken))
                {
                    dataConnectionReceived = true;
                }

                await writer.WriteLineAsync("226 Done");

                continue;
            }

            await writer.WriteLineAsync(command switch
            {
                "USER" => "230 Logged in",
                "PWD" => "257 \"/\" is the current directory",
                "PASV" => $"227 Entering Passive Mode ({passiveAddress})",
                "EPSV" => $"229 Entering Extended Passive Mode ({passiveAddress})",
                _ => "200 OK",
            });
        }

        return dataConnectionReceived;
    }

    // Answers the FTP greeting and AUTH TLS, then starts TLS as the server and returns the server name the client sent.
    private static async Task<string> ReadTlsServerNameAsync(TcpClient client, X509Certificate2 certificate, CancellationToken cancellationToken)
    {
        var stream = client.GetStream();

        // The client only starts TLS after the 234 answer, so the reader cannot buffer any of the handshake.
        using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
        using (var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true })
        {
            await writer.WriteLineAsync("220 Ready");

            string line;

            while ((line = await reader.ReadLineAsync(cancellationToken)) != null && !line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("200 OK");
            }

            await writer.WriteLineAsync("234 Starting TLS");
        }

        string serverName = null;

        await using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        await tls.AuthenticateAsServerAsync(
            new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (_, hostName) =>
                {
                    serverName = hostName;

                    return certificate;
                },
            },
            cancellationToken);

        return serverName;
    }

    private static X509Certificate2 CreateCertificate(string hostName)
    {
        using var key = RSA.Create(2048);

        var request = new CertificateRequest($"CN={hostName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12, "test"), "test", X509KeyStorageFlags.Exportable);
    }

    private static FtpRemoteFileClientFactory CreateFtpFactory(IRemoteFileEgressPolicy policy)
    {
        return new FtpRemoteFileClientFactory(
            new DataProtectionCredentialReader(new EphemeralDataProtectionProvider()),
            Options.Create(new FtpOptions()),
            policy,
            NullLogger<FtpRemoteFileClientFactory>.Instance);
    }

    private static FtpResourceTypeHandler CreateFtpHandler(IRemoteFileEgressPolicy policy)
    {
        return new FtpResourceTypeHandler(
            new DataProtectionCredentialReader(new EphemeralDataProtectionProvider()),
            Options.Create(new FtpOptions()),
            policy,
            NullLogger<FtpResourceTypeHandler>.Instance);
    }

    private static SftpRemoteFileClientFactory CreateSftpFactory(IRemoteFileEgressPolicy policy)
    {
        return new SftpRemoteFileClientFactory(new DataProtectionCredentialReader(new EphemeralDataProtectionProvider()), policy, NullLogger<SftpRemoteFileClientFactory>.Instance);
    }

    private static SftpConnectionMetadata CreateSftpMetadata(int port)
    {
        return new SftpConnectionMetadata
        {
            Host = ServerHost,
            Port = port,
            Username = "user",
            Password = "password",
            HostKeyFingerprint = "SHA256:not-the-server-key",
            ConnectionTimeout = 5,
        };
    }

    private static FileSource CreateProxiedSftpSource(string proxyType, int proxyPort)
    {
        var metadata = CreateSftpMetadata(2222);
        metadata.ProxyType = proxyType;
        metadata.ProxyHost = ProxyHost;
        metadata.ProxyPort = proxyPort;

        // These tests read what the client sends the proxy. SSH.NET gives up when the callback reporting the connection has
        // not run within the timeout, which on a busy build agent can take over 5 seconds, and then closes the socket
        // without sending anything. The tests close the socket once they have read, so a longer timeout does not slow them.
        metadata.ConnectionTimeout = 30;

        var source = new FileSource { ItemId = "source-1" };
        source.Put(metadata);

        return source;
    }

    private static TcpListener StartListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return listener;
    }

    private static int GetPort(TcpListener listener)
    {
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<TcpClient> AcceptAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        return await listener.AcceptTcpClientAsync(cancellationToken).AsTask().WaitAsync(_acceptTimeout, cancellationToken);
    }

    private static McpResource CreateResource<T>(T metadata)
        where T : class, new()
    {
        var resource = new McpResource
        {
            ItemId = "resource-1",
            Resource = new Resource { Uri = "test://resource", Name = "resource" },
        };

        resource.Put(metadata);

        return resource;
    }

    private sealed class LoopbackEgressPolicy : IRemoteFileEgressPolicy
    {
        private readonly ConcurrentQueue<(string Host, int Port)> _requests = new();
        private readonly IPAddress[] _serverAddresses;

        public LoopbackEgressPolicy(params IPAddress[] serverAddresses)
        {
            _serverAddresses = serverAddresses.Length > 0 ? serverAddresses : [IPAddress.Loopback];
        }

        public IEnumerable<(string Host, int Port)> Requests => _requests;

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, int port, CancellationToken cancellationToken = default)
        {
            _requests.Enqueue((host, port));

            return Task.FromResult<IReadOnlyList<IPAddress>>(host == ServerHost ? _serverAddresses : [IPAddress.Loopback]);
        }
    }

    private sealed class RefusingEgressPolicy : IRemoteFileEgressPolicy
    {
        public const string Message = "The test policy refuses 10.0.0.5.";

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, int port, CancellationToken cancellationToken = default)
        {
            throw new RemoteFileEgressDeniedException(Message);
        }
    }
}
