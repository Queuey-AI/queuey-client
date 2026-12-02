using System.Net;
using System.Net.Sockets;
using Queuey.Server.Hosting;

namespace Queuey.Server.Hosting.Tests;

/// <summary>
/// Where the test delivery's receiver listens. Under Docker Desktop the containers reach this machine's loopback
/// interface as <c>host.docker.internal</c>; under Docker Engine on Linux they reach the Docker bridge's address, and a
/// receiver on 127.0.0.1 never hears them. Found 2026-12-02 on a clean Linux runner: the installation started, and the
/// test event never arrived.
/// </summary>
[Collection(nameof(DockerSeam))]
public sealed class TestDeliveryAddressTests : IDisposable
{
    private const string Ask = "compose exec -T server getent hosts host.docker.internal";
    private static readonly IPAddress Bridge = IPAddress.Parse("172.17.0.1");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "queuey-test-delivery-address", Guid.NewGuid().ToString("N"));
    private readonly ServerFolder _folder;
    private readonly List<string> _calls = new();
    private Func<DockerResult> _answer = () => new DockerResult(0, "172.17.0.1      host.docker.internal\n", "");

    public TestDeliveryAddressTests()
    {
        Directory.CreateDirectory(_dir);
        _folder = new ServerFolder(_dir);
        ServerDocker.Runner = (call, _) =>
        {
            _calls.Add(string.Join(" ", call.Args));
            return Task.FromResult(_answer());
        };
        TestDelivery.IsLinux = () => true;
        TestDelivery.IsOnThisMachine = address => address.Equals(Bridge);
    }

    public void Dispose()
    {
        ServerDocker.Runner = (_, _) => throw new InvalidOperationException("No docker outside a test.");
        TestDelivery.IsLinux = OperatingSystem.IsLinux;
        TestDelivery.IsOnThisMachine = address => IPAddress.IsLoopback(address);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task On_Linux_the_receiver_listens_where_the_server_container_finds_this_machine()
    {
        IPAddress address = await TestDelivery.AddressContainersReachAsync(_folder, CancellationToken.None);

        Assert.Equal(Bridge, address);
        Assert.Equal(new[] { Ask }, _calls);
    }

    [Fact]
    public async Task Off_Linux_the_receiver_listens_on_the_loopback_interface_and_docker_is_not_asked()
    {
        TestDelivery.IsLinux = () => false;

        IPAddress address = await TestDelivery.AddressContainersReachAsync(_folder, CancellationToken.None);

        Assert.Equal(IPAddress.Loopback, address);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task An_address_that_is_not_this_machines_keeps_the_loopback_interface()
    {
        // Docker Desktop på Linux: navnet peker inn i Desktops egen VM, og den sender videre til loopback.
        _answer = () => new DockerResult(0, "192.168.65.254  host.docker.internal\n", "");

        IPAddress address = await TestDelivery.AddressContainersReachAsync(_folder, CancellationToken.None);

        Assert.Equal(IPAddress.Loopback, address);
    }

    [Theory]
    [InlineData(2, "", "getent: not found")]
    [InlineData(0, "", "")]
    [InlineData(0, "not an address  host.docker.internal\n", "")]
    public async Task An_answer_that_names_no_address_keeps_the_loopback_interface(int exit, string stdout, string stderr)
    {
        _answer = () => new DockerResult(exit, stdout, stderr);

        IPAddress address = await TestDelivery.AddressContainersReachAsync(_folder, CancellationToken.None);

        Assert.Equal(IPAddress.Loopback, address);
    }

    [Fact]
    public async Task A_docker_that_cannot_be_asked_keeps_the_loopback_interface()
    {
        _answer = () => throw new InvalidOperationException("docker is gone");

        IPAddress address = await TestDelivery.AddressContainersReachAsync(_folder, CancellationToken.None);

        Assert.Equal(IPAddress.Loopback, address);
    }

    [Fact]
    public async Task The_receiver_answers_on_the_address_it_was_started_on()
    {
        using var receiver = TestDelivery.Receiver.Start(IPAddress.Loopback);
        Task waiting = receiver.WaitForAsync("/n0nce", "n0nce", CancellationToken.None);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, receiver.Port);
        byte[] request = "POST /n0nce HTTP/1.1\r\nHost: host.docker.internal\r\nContent-Length: 5\r\n\r\nn0nce"u8.ToArray();
        await client.GetStream().WriteAsync(request);
        var answer = new byte[64];
        int read = await client.GetStream().ReadAsync(answer);

        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.StartsWith("HTTP/1.1 200 OK", System.Text.Encoding.ASCII.GetString(answer, 0, read));
    }
}
