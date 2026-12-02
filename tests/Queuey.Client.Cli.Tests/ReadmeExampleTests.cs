using System.Text.Json;
using System.Text.RegularExpressions;
using Queuey.Client.Cli;

namespace Queuey.Client.Cli.Tests;

/// <summary>
/// Eksemplene på queuey.deploy.json i README-en er det en agent eller en person kopierer først. Det første
/// av dem hadde en flat <c>workspace.baseUrl</c>, som parseren avviser, uten at noe fanget det (funnet
/// 2026-10-05). Hvert eksempel kjøres derfor gjennom <c>apply --dry-run</c>, slik en bruker ville gjort.
/// </summary>
[Collection(ConsoleCollection.Name)]
public sealed class ReadmeExampleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "queuey-readme-tests", Guid.NewGuid().ToString("N"));

    public ReadmeExampleTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>The line each deployment-file example starts on, for the test's name.</summary>
    public static TheoryData<int> ExampleLines()
    {
        var lines = new TheoryData<int>();
        foreach (int line in DeploymentFileExamples().Keys)
            lines.Add(line);
        return lines;
    }

    [Fact]
    public void The_readme_says_the_packages_are_stable_on_nuget_and_that_an_app_publishes_with_a_signing_key()
    {
        // Blindtesten 2026-10-09 (funn 7) og docs-agenten: README sa at ingenting var på NuGet, og kalte ApiKey en
        // «license-wide FullAccess key». Fra 1.0.0 (2026-12-02) er pakkene stabile, og en --prerelease i en installasjonslinje
        // ville hentet en eldre preview der en nyere finnes, eller en fremtidig preview i stedet for den stabile.
        string readme = File.ReadAllText(Path.Combine(RepoRoot(), "README.md"));

        Assert.DoesNotContain("nothing is on NuGet", readme);
        Assert.DoesNotContain("FullAccess", readme);
        Assert.DoesNotContain("early preview", readme);
        Assert.Contains("signing key", readme);
        Assert.Contains(readme.Split('\n'), l => l.Contains("dotnet add package", StringComparison.Ordinal));
        Assert.DoesNotContain("--prerelease", readme);
    }

    [Fact]
    public void The_readme_has_deployment_file_examples_to_check()
    {
        // Vakt mot at uttrekket stille finner ingenting, så teorien under består uten å ha sjekket noe.
        Assert.True(DeploymentFileExamples().Count >= 3, "Expected the README's deployment-file examples to be found.");
    }

    [Theory]
    [MemberData(nameof(ExampleLines))]
    public async Task Every_deployment_file_in_the_readme_passes_a_dry_run(int line)
    {
        string example = DeploymentFileExamples()[line];
        string path = Path.Combine(_dir, "queuey.deploy.json");
        File.WriteAllText(path, example);

        // Et eksempel med profiler (F2.7) kjøres én gang per profil, slik `apply --profile` kjører det: hver av dem skal gi
        // ${VAR}-ene verdier som består. Uten profiler, én gang, som før.
        string?[] profiles = ProfilesOf(example) is { Length: > 0 } names ? names : new string?[] { null };
        foreach (string? profile in profiles)
        {
            string[] args = profile is null
                ? new[] { "--file", path, "--dry-run" }
                : new[] { "--file", path, "--dry-run", "--profile", profile };
            string where = profile is null ? $"README.md line {line}" : $"README.md line {line}, --profile {profile}";

            CliRun run;
            try
            {
                run = await CliHarness.RunAsync(() => ApplyCommand.RunAsync(args));
            }
            catch (QueueyConfigurationException ex)
            {
                Assert.Fail($"{where}: {ex.Message}");
                return;
            }

            Assert.True(run.Exit == ExitCodes.Success, $"{where}: exit {run.Exit}. {run.Stdout}{run.Stderr}");
            Assert.Contains("Nothing was sent.", run.Stdout);
        }
    }

    [Fact]
    public void The_readme_shows_a_deployment_file_with_profiles()
    {
        // Vakt mot at profil-eksemplet (F2.7) faller ut av uttrekket, så teorien over aldri kjører det med --profile.
        Assert.Contains(DeploymentFileExamples().Values, example => ProfilesOf(example).Length >= 2);
    }

    /// <summary>
    /// Each <c>json</c> or <c>jsonc</c> block in README.md that is a deployment file, by the line its
    /// fence is on. Output examples (a dry run's JSON carries <c>schemaVersion</c>) are not files.
    /// </summary>
    private static Dictionary<int, string> DeploymentFileExamples()
    {
        string readme = File.ReadAllText(Path.Combine(RepoRoot(), "README.md")).Replace("\r\n", "\n");
        var examples = new Dictionary<int, string>();

        foreach (Match block in Regex.Matches(readme, "^```jsonc?\n(.*?)^```", RegexOptions.Multiline | RegexOptions.Singleline))
        {
            string body = block.Groups[1].Value;
            bool isFile = body.Contains("\"queues\"") || body.Contains("\"workspace\"");
            if (isFile && !body.Contains("\"schemaVersion\""))
                examples[readme[..block.Index].Count(c => c == '\n') + 1] = body;
        }

        return examples;
    }

    /// <summary>The profiles a deployment-file example declares, in order: none for most.</summary>
    private static string[] ProfilesOf(string example)
    {
        using JsonDocument document = JsonDocument.Parse(example,
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return document.RootElement.TryGetProperty("profiles", out JsonElement profiles) && profiles.ValueKind == JsonValueKind.Object
            ? profiles.EnumerateObject().Select(p => p.Name).ToArray()
            : Array.Empty<string>();
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Queuey.Client.sln")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Could not find the repository root (Queuey.Client.sln).");
    }
}
