using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using PlainCommander.Core.Network;
using Xunit;

namespace PlainCommander.Core.Tests;

public sealed class ServerProbeTests
{
    private static readonly IPAddress Nas = IPAddress.Parse("192.0.2.10");
    private static readonly IPAddress Nas6 = IPAddress.Parse("2001:db8::10");

    private DateTime _now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
    private int _connects;

    private ServerProbe Probe(Func<IPAddress, CancellationToken, Task> connect, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) =>
        new(resolve ?? ((_, _) => Task.FromResult(new[] { Nas })), (a, t) => { _connects++; return connect(a, t); }, () => _now)
        {
            ResolveBudget = TimeSpan.FromMilliseconds(200),
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
        };

    private static Task Refused(IPAddress a, CancellationToken t) => Task.FromException(new SocketException((int)SocketError.ConnectionRefused));

    private static Task Accepted(IPAddress a, CancellationToken t) => Task.CompletedTask;

    private static Task Silent(IPAddress a, CancellationToken t) => Task.Delay(Timeout.Infinite, t);

    [Theory]
    [InlineData(@"\\nas\media\films", "nas")]
    [InlineData(@"\\192.168.1.5\share", "192.168.1.5")]
    [InlineData("net://nas", "nas")]
    [InlineData("net://", null)]
    [InlineData(@"\\wsl.localhost\Ubuntu\home", null)]
    [InlineData(@"\\wsl$\Ubuntu", null)]
    [InlineData(@"\\dav.example.com@SSL\DavWWWRoot", null)]
    [InlineData(@"\\?\C:\Windows", null)]
    [InlineData("/home/user", null)]
    public void The_server_is_found_only_for_SMB_paths(string path, string? server) =>
        ServerProbe.ServerOf(path).Should().Be(server);

    [Fact]
    public async Task A_refused_connection_means_down()
    {
        (await Probe(Refused).ReachAsync(@"\\nas\media", TestContext.Current.CancellationToken)).Should().Be(ServerReach.Down);
    }

    [Fact]
    public async Task No_answer_within_the_connect_timeout_means_down()
    {
        (await Probe(Silent).ReachAsync(@"\\nas\media", TestContext.Current.CancellationToken)).Should().Be(ServerReach.Down);
    }

    [Fact]
    public async Task One_address_that_answers_is_enough()
    {
        var probe = Probe((a, t) => a.Equals(Nas6) ? Task.CompletedTask : Silent(a, t), (_, _) => Task.FromResult(new[] { Nas, Nas6 }));

        (await probe.ReachAsync(@"\\nas\media", TestContext.Current.CancellationToken)).Should().Be(ServerReach.Up);
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_in_time_is_left_to_Windows()
    {
        var probe = Probe(Accepted, (_, t) => Task.Delay(Timeout.Infinite, t).ContinueWith(_ => Array.Empty<IPAddress>(), TaskScheduler.Default));

        (await probe.ReachAsync(@"\\slowname\media", TestContext.Current.CancellationToken)).Should().Be(ServerReach.Unknown);
        _connects.Should().Be(0);
    }

    [Fact]
    public async Task A_name_the_resolver_does_not_know_is_left_to_Windows_too()
    {
        var probe = Probe(Accepted, (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)));

        (await probe.ReachAsync(@"\\netbiosonly\media", TestContext.Current.CancellationToken)).Should().Be(ServerReach.Unknown);
    }

    [Fact]
    public async Task Answers_are_reused_only_for_a_moment()
    {
        var up = Probe(Accepted);
        await up.ReachAsync(@"\\nas\a", TestContext.Current.CancellationToken);
        _now += TimeSpan.FromSeconds(2);
        (await up.ReachAsync(@"\\NAS\b", TestContext.Current.CancellationToken)).Should().Be(ServerReach.Up);
        _connects.Should().Be(1, "both panels refreshing at once share one connection");
        _now += TimeSpan.FromSeconds(2);
        await up.ReachAsync(@"\\nas\a", TestContext.Current.CancellationToken);
        _connects.Should().Be(2, "a server that may have gone away since is asked again");

        _connects = 0;
        var down = Probe(Refused);
        await down.ReachAsync(@"\\nas\a", TestContext.Current.CancellationToken);
        _now += TimeSpan.FromSeconds(4);
        await down.ReachAsync(@"\\nas\a", TestContext.Current.CancellationToken);
        _connects.Should().Be(1, "a server just found down is not knocked on again at once");
        _now += TimeSpan.FromSeconds(2);
        await down.ReachAsync(@"\\nas\a", TestContext.Current.CancellationToken);
        _connects.Should().Be(2, "its return is noticed soon");
    }

    [Fact]
    public async Task Local_paths_are_never_probed()
    {
        (await Probe(Accepted).ReachAsync(@"C:\Users", TestContext.Current.CancellationToken)).Should().Be(ServerReach.Unknown);
        _connects.Should().Be(0);
    }
}
