using System.Net;
using System.Net.Sockets;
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
using CrestApps.Core.Models;
using CrestApps.Core.Security;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Renci.SshNet.Common;

namespace CrestApps.Core.Tests.Framework.AI.FileTransfer;

/// <summary>
/// Verifies which password the FTP and SFTP file sources and MCP resources use.
/// </summary>
public sealed class RemoteFileCredentialTests
{
    private readonly EphemeralDataProtectionProvider _dataProtectionProvider = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ftp_SendsTheStoredPassword(bool isFileSource)
    {
        var storedValue = _dataProtectionProvider.CreateProtector(FtpResourceConstants.DataProtectionPurpose).Protect("stored-password");

        Assert.Equal("stored-password", await GetSentFtpPasswordAsync(isFileSource, storedValue, new DataProtectionCredentialReader(_dataProtectionProvider)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ftp_NeverSendsAPasswordThatCannotBeDecrypted(bool isFileSource)
    {
        var password = await GetSentFtpPasswordAsync(isFileSource, "stored-in-clear", new DataProtectionCredentialReader(_dataProtectionProvider));

        Assert.True(string.IsNullOrEmpty(password));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ftp_SendsThePasswordTheHostSupplies(bool isFileSource)
    {
        var credentialReader = new RecordingCredentialReader(_ => "password-from-host");

        Assert.Equal("password-from-host", await GetSentFtpPasswordAsync(isFileSource, storedValue: null, credentialReader));

        var context = Assert.Single(credentialReader.Contexts);
        Assert.Equal("item-1", Assert.IsAssignableFrom<CatalogItem>(context.Owner).ItemId);
        Assert.Equal(nameof(FtpConnectionMetadata.Password), context.Name);
        Assert.Equal(FtpResourceConstants.DataProtectionPurpose, context.DataProtectionPurpose);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ftp_GoesOnWithoutAPasswordWhenTheHostsStoreTimesOut(bool isFileSource)
    {
        var password = await GetSentFtpPasswordAsync(isFileSource, "stored-ciphertext", new RecordingCredentialReader(_ => throw new TaskCanceledException("The secret store timed out.")));

        Assert.True(string.IsNullOrEmpty(password));
    }

    [Fact]
    public async Task Sftp_HandlesAHostThatCannotSupplyTheCredential()
    {
        var credentialReader = new RecordingCredentialReader(_ => throw new TaskCanceledException("The secret store timed out."));
        var factory = new SftpRemoteFileClientFactory(credentialReader, new RefusingEgressPolicy(), NullLogger<SftpRemoteFileClientFactory>.Instance);

        // The file source goes on without it, as far as asking the policy for the address.
        await Assert.ThrowsAsync<RemoteFileEgressDeniedException>(() => factory.CreateAsync(CreateSource(CreateSftpMetadata()), TestContext.Current.CancellationToken));

        // The resource says that it can't be read, not that there is none, also when it still has an older value stored.
        var metadata = CreateSftpMetadata();

        foreach (var storedValue in new[] { null, "stored-ciphertext" })
        {
            metadata.Password = storedValue;

            var exception = await Assert.ThrowsAsync<McpException>(() => ReadSftpResourceAsync(CreateResource(metadata), credentialReader));

            Assert.Contains("can't be read", exception.Message);
        }
    }

    [Fact]
    public async Task SftpResourceHandler_ReadsEachStoredCredentialOnce()
    {
        var credentialReader = new RecordingCredentialReader(context => context.Name == nameof(SftpConnectionMetadata.Password) ? "password" : null);
        var metadata = CreateSftpMetadata();
        metadata.Password = "stored";
        var resource = CreateResource(metadata);

        Assert.Contains("does not allow SFTP connections", await ReadSftpResourceAsync(resource, credentialReader));

        AssertSftpContexts(
            credentialReader,
            resource,
            nameof(SftpConnectionMetadata.Password),
            nameof(SftpConnectionMetadata.PrivateKey),
            nameof(SftpConnectionMetadata.Passphrase),
            nameof(SftpConnectionMetadata.ProxyPassword));
    }

    [Fact]
    public async Task SftpFactory_AsksTheHostForThePasswordAndTheProxyPassword()
    {
        var credentialReader = new RecordingCredentialReader(context => context.Name == nameof(SftpConnectionMetadata.PrivateKey) ? null : "from-host");
        var factory = new SftpRemoteFileClientFactory(credentialReader, new RefusingEgressPolicy(), NullLogger<SftpRemoteFileClientFactory>.Instance);
        var source = CreateSource(CreateSftpMetadata());

        await Assert.ThrowsAnyAsync<Exception>(() => factory.CreateAsync(source, TestContext.Current.CancellationToken));

        AssertSftpContexts(credentialReader, source, nameof(SftpConnectionMetadata.Password), nameof(SftpConnectionMetadata.PrivateKey), nameof(SftpConnectionMetadata.ProxyPassword));
    }

    [Fact]
    public async Task SftpResourceHandler_ConnectsWithACredentialOnlyTheHostHas()
    {
        var credentialReader = new RecordingCredentialReader(context => context.Name == nameof(SftpConnectionMetadata.PrivateKey) ? null : "from-host");
        var resource = CreateResource(CreateSftpMetadata());

        var text = await ReadSftpResourceAsync(resource, credentialReader);

        // The policy refuses the address, so the handler got past the check for a credential.
        Assert.Contains("does not allow SFTP connections", text);
        Assert.All(credentialReader.Contexts, context => Assert.Same(resource, context.Owner));
        Assert.Contains(credentialReader.Contexts, context => context.Name == nameof(SftpConnectionMetadata.Passphrase));
        Assert.Contains(credentialReader.Contexts, context => context.Name == nameof(SftpConnectionMetadata.ProxyPassword));
    }

    [Fact]
    public async Task SftpResourceHandler_ReportsThatThereIsNoCredential()
    {
        var text = await ReadSftpResourceAsync(CreateResource(CreateSftpMetadata()), new DataProtectionCredentialReader(_dataProtectionProvider));

        Assert.Equal("No authentication method provided. Please provide a password or private key.", text);
    }

    [Fact]
    public async Task SftpResourceHandler_UsesAPasswordThatCannotBeDecryptedAsItIsStored()
    {
        var metadata = CreateSftpMetadata();
        metadata.Password = "stored-in-clear";

        var text = await ReadSftpResourceAsync(CreateResource(metadata), new DataProtectionCredentialReader(_dataProtectionProvider));

        Assert.Contains("does not allow SFTP connections", text);
    }

    [Fact]
    public async Task SftpFactory_GoesOnWithoutAPrivateKeyThatCannotBeDecrypted_WhileTheResourceHandlerUsesItAsStored()
    {
        var metadata = CreateSftpMetadata();
        metadata.PrivateKey = "not-a-private-key";
        var credentialReader = new DataProtectionCredentialReader(_dataProtectionProvider);
        var factory = new SftpRemoteFileClientFactory(credentialReader, new RefusingEgressPolicy(), NullLogger<SftpRemoteFileClientFactory>.Instance);

        // Without the key it gets as far as asking the policy for the address.
        await Assert.ThrowsAsync<RemoteFileEgressDeniedException>(() => factory.CreateAsync(CreateSource(metadata), TestContext.Current.CancellationToken));

        // With the key as it is stored, SSH.NET can't parse it.
        await Assert.ThrowsAsync<SshException>(() => ReadSftpResourceAsync(CreateResource(metadata), credentialReader));
    }

    [Fact]
    public async Task SftpConnector_RequiresACredentialUnlessTheHostSuppliesIt()
    {
        var metadata = CreateSftpMetadata();

        Assert.False((await ValidateAsync(new DataProtectionCredentialReader(_dataProtectionProvider))).Succeeded);
        Assert.True((await ValidateAsync(new RecordingCredentialReader(_ => "from-host"))).Succeeded);
        Assert.True((await ValidateAsync(new RecordingCredentialReader(_ => throw new HttpRequestException("The secret store is down.")))).Succeeded);

        metadata.Password = "  ";

        Assert.False((await ValidateAsync(new DataProtectionCredentialReader(_dataProtectionProvider))).Succeeded);

        async Task<ValidationResultDetails> ValidateAsync(ICredentialReader credentialReader)
        {
            var result = new ValidationResultDetails();
            var connector = new SftpIngestionConnector(
                new SftpRemoteFileClientFactory(credentialReader, new RefusingEgressPolicy(), NullLogger<SftpRemoteFileClientFactory>.Instance),
                credentialReader,
                NullLogger<SftpIngestionConnector>.Instance);

            await connector.ValidateAsync(CreateSource(metadata), result, TestContext.Current.CancellationToken);

            return result;
        }
    }

    private static void AssertSftpContexts(RecordingCredentialReader credentialReader, ExtensibleEntity owner, params string[] names)
    {
        Assert.Equal(names, credentialReader.Contexts.Select(context => context.Name));
        Assert.All(credentialReader.Contexts, context =>
        {
            Assert.Same(owner, context.Owner);
            Assert.Equal(SftpResourceConstants.DataProtectionPurpose, context.DataProtectionPurpose);
        });
    }

    private static async Task<string> ReadSftpResourceAsync(McpResource resource, ICredentialReader credentialReader)
    {
        var handler = new SftpResourceTypeHandler(credentialReader, new RefusingEgressPolicy(), NullLogger<SftpResourceTypeHandler>.Instance);
        var result = await handler.ReadAsync(resource, new Dictionary<string, string> { ["path"] = "file.txt" }, TestContext.Current.CancellationToken);

        return Assert.IsType<TextResourceContents>(Assert.Single(result.Contents)).Text;
    }

    // Signs in to a server that refuses every login, and returns the password it was sent.
    private static async Task<string> GetSentFtpPasswordAsync(bool isFileSource, string storedValue, ICredentialReader credentialReader)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var metadata = new FtpConnectionMetadata
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Username = "user",
            Password = storedValue,
            EncryptionMode = "None",
            ConnectTimeout = 10,
            ReadTimeout = 10,
        };
        var options = Options.Create(new FtpOptions { AllowUnencrypted = true });
        var policy = new LoopbackEgressPolicy();

        var connecting = Task.Run(async () =>
        {
            if (isFileSource)
            {
                await new FtpRemoteFileClientFactory(credentialReader, options, policy, NullLogger<FtpRemoteFileClientFactory>.Instance)
                    .CreateAsync(CreateSource(metadata), timeout.Token);

                return;
            }

            await new FtpResourceTypeHandler(credentialReader, options, policy, NullLogger<FtpResourceTypeHandler>.Instance)
                .ReadAsync(CreateResource(metadata), new Dictionary<string, string> { ["path"] = "file.txt" }, timeout.Token);
        }, timeout.Token);

        var password = await ReceivePasswordAsync(listener, timeout.Token);

        await Record.ExceptionAsync(() => connecting);

        return password;
    }

    private static async Task<string> ReceivePasswordAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
        await using var writer = new StreamWriter(client.GetStream(), Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };

        await writer.WriteLineAsync("220 Ready.".AsMemory(), cancellationToken);

        while (await reader.ReadLineAsync(cancellationToken) is { } command)
        {
            if (command.StartsWith("PASS", StringComparison.OrdinalIgnoreCase))
            {
                await writer.WriteLineAsync("530 Login incorrect.".AsMemory(), cancellationToken);

                return command[4..].Trim();
            }

            var answer = command.StartsWith("USER", StringComparison.OrdinalIgnoreCase)
                ? "331 Password required."
                : "502 Not implemented.";

            await writer.WriteLineAsync(answer.AsMemory(), cancellationToken);
        }

        return null;
    }

    private static SftpConnectionMetadata CreateSftpMetadata()
        => new() { Host = "files.example.test", Username = "user", HostKeyFingerprint = "SHA256:not-the-server-key" };

    private static FileSource CreateSource<T>(T metadata)
        where T : new()
    {
        var source = new FileSource { ItemId = "item-1" };
        source.Put(metadata);

        return source;
    }

    private static McpResource CreateResource<T>(T metadata)
        where T : new()
    {
        var resource = new McpResource
        {
            ItemId = "item-1",
            Resource = new Resource { Uri = "file://item-1/{path}", Name = "resource", MimeType = "text/plain" },
        };
        resource.Put(metadata);

        return resource;
    }

    private sealed class LoopbackEgressPolicy : IRemoteFileEgressPolicy
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, int port, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Loopback]);
    }

    private sealed class RefusingEgressPolicy : IRemoteFileEgressPolicy
    {
        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, int port, CancellationToken cancellationToken = default)
            => throw new RemoteFileEgressDeniedException("Refused.");
    }
}
