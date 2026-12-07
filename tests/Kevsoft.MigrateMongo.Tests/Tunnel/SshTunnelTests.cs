using System.Net;
using System.Net.Sockets;
using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Tunnel;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Tunnel;

public sealed class SshTunnelTests
{
    [Theory]
    [InlineData("3.5.0")]
    [InlineData("3.11.2")]
    public async Task Socks_mode_needs_driver_3_12_or_later(string driver)
    {
        var config = new TunnelConfig { Host = "bastion.invalid", User = "u", Password = "p", Mode = "socks" };

        var error = await Should.ThrowAsync<ConfigException>(() =>
            SshTunnel.OpenAsync(config, "mongodb://db", driver, false, _ => { }, CancellationToken.None));

        error.Message.ShouldContain($"MongoDB.Driver 3.12.0 or later in the migrations project (it has {driver})");
        error.Message.ShouldContain("mode: local");
    }

    [Fact]
    public async Task Cancelling_while_connecting_closes_the_connection()
    {
        // A server that accepts the connection but never answers, so the SSH handshake waits until it's cancelled.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var config = new TunnelConfig { Host = "127.0.0.1", Port = ((IPEndPoint)server.LocalEndpoint).Port, User = "u", Password = "p", Mode = "local" };
        using var cancellation = new CancellationTokenSource();

        var opening = SshTunnel.OpenAsync(config, "mongodb://db:27017", null, true, _ => { }, cancellation.Token);
        using var accepted = await server.AcceptSocketAsync(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => opening);

        // The client's side was closed: reading sees the end of the stream (after its SSH banner) rather than waiting.
        var buffer = new byte[1024];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (await accepted.ReceiveAsync(buffer, SocketFlags.None, timeout.Token) > 0)
        {
        }
    }
}
