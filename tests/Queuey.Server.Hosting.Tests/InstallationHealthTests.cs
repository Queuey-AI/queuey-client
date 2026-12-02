using Queuey.Client;
using Queuey.Server.Hosting;

namespace Queuey.Server.Hosting.Tests;

/// <summary>
/// When <c>queuey server start</c> says the installation runs. A service that crashes and is started again by Docker is
/// "restarting", not "running": the wait used to look only at running services, so a console in a crash loop was
/// reported as running. Found 2026-12-02 on a clean Linux runner.
/// </summary>
[Collection(nameof(DockerSeam))]
public sealed class InstallationHealthTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "queuey-installation-health", Guid.NewGuid().ToString("N"));
    private readonly ServerFolder _folder;
    private readonly TimeSpan _pollBefore = Installation.PollInterval;
    private string _ps = "";

    public InstallationHealthTests()
    {
        Directory.CreateDirectory(_dir);
        _folder = new ServerFolder(_dir);
        Installation.PollInterval = TimeSpan.FromMilliseconds(10);
        ServerDocker.Runner = (_, _) => Task.FromResult(new DockerResult(0, _ps, ""));
    }

    public void Dispose()
    {
        ServerDocker.Runner = (_, _) => throw new InvalidOperationException("No docker outside a test.");
        Installation.PollInterval = _pollBefore;
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Service(string name, string state, string health = "", int exitCode = 0)
        => $$"""{"Service":"{{name}}","State":"{{state}}","Health":"{{health}}","ExitCode":{{exitCode}}}""";

    private static readonly string[] Settled =
    {
        Service("setup", "exited"), Service("migrate", "exited"), Service("keycloak-db", "exited"),
        Service("postgres", "running", "healthy"), Service("redis", "running", "healthy"),
        Service("server", "running", "healthy"), Service("keycloak", "running", "healthy"),
    };

    private Task Wait() => Installation.WaitForHealthyAsync(_folder, TimeSpan.FromMilliseconds(150), CancellationToken.None);

    [Fact]
    public async Task Every_service_running_and_healthy_and_the_one_shot_jobs_done_is_a_running_installation()
    {
        _ps = string.Join("\n", Settled.Append(Service("console", "running", "healthy")));

        await Wait();
    }

    [Fact]
    public async Task A_service_without_a_health_check_counts_when_it_runs()
    {
        _ps = string.Join("\n", Settled.Append(Service("console", "running")));

        await Wait();
    }

    [Theory]
    [InlineData("restarting", "", "console is restarting")]
    [InlineData("exited", "", "console is exited")]
    [InlineData("created", "", "console is created")]
    [InlineData("running", "starting", "console is starting")]
    [InlineData("running", "unhealthy", "console is unhealthy")]
    public async Task A_service_that_does_not_run_healthy_is_not_a_running_installation(string state, string health, string said)
    {
        _ps = string.Join("\n", Settled.Append(Service("console", state, health, exitCode: 1)));

        QueueyException refused = await Assert.ThrowsAsync<QueueyException>(Wait);

        Assert.Contains(said, refused.Message);
        Assert.Contains("queuey server logs console", refused.SuggestedAction);
    }
}
