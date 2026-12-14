using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Queuey.Server.Hosting;

/// <summary>
/// The installation's license as the server judges it, from <c>Queuey.Server.dll license --format json</c>. The fields are
/// the server's; a field it leaves out is null here. <c>termsVersion</c> and <c>termsAcceptedAt</c> are the terms the
/// installation accepted and when it first started with them (servers with the terms gate, 2026-12-07).
/// <c>fileReason</c> is why the license file gives no license, said of the file alone, without the volume that
/// <c>reason</c> names when the installation is frozen (servers from 1.0.1); null when the file gives one or the server
/// is older.
/// </summary>
internal sealed record InstallationLicense(
    string? Edition,
    string Plan,
    string State,
    string? Reason,
    string? LicenseId,
    string? Customer,
    string? Environment,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? GraceEndsAt,
    DateTimeOffset? UnlimitedUntil,
    long? ReceivedLimit,
    long? ReceivedLastDays,
    int? VolumeWindowDays,
    Guid? InstallationId,
    DateTimeOffset? InstalledAt,
    string? Version,
    string? ActivationCode,
    string? TermsVersion = null,
    DateTimeOffset? TermsAcceptedAt = null,
    string? FileReason = null);

/// <summary>
/// What the server answered about its license: the object it wrote, read both as it is and as an
/// <see cref="InstallationLicense"/>, or, when there is none, why.
/// </summary>
/// <param name="Json">The server's object, unchanged; null when there is none.</param>
/// <param name="License">The same object read; null when there is none.</param>
/// <param name="Unavailable">Why there is no license to show, as the rest of a sentence after "License: "; null when there is one.</param>
/// <param name="Problem">The same reason as a kind, for a caller that acts on it; <see cref="LicenseAnswerProblem.None"/> when the license is the one asked for.</param>
internal sealed record LicenseAnswer(JsonElement? Json, InstallationLicense? License, string? Unavailable, LicenseAnswerProblem Problem = LicenseAnswerProblem.None)
{
    public static LicenseAnswer Missing(string why, LicenseAnswerProblem problem = LicenseAnswerProblem.NotAsked) => new(null, null, why, problem);
}

/// <summary>Why a <see cref="LicenseAnswer"/> has no license.</summary>
internal enum LicenseAnswerProblem
{
    /// <summary>There is a license.</summary>
    None,

    /// <summary>The server was not asked, as when it is not running.</summary>
    NotAsked,

    /// <summary>The server did not answer within <see cref="ServerLicense.Timeout"/>.</summary>
    TimedOut,

    /// <summary><c>docker compose exec</c> failed, or the license command ended with an error.</summary>
    Failed,

    /// <summary>The server is from before the license command.</summary>
    OlderServer,

    /// <summary>The server answered, and the answer is not a license.</summary>
    NotALicense,

    /// <summary>
    /// The server answered with a license, and it is not the one it was asked to judge. The answer keeps that license, so
    /// this is the one case with both a license and a problem.
    /// </summary>
    AnotherLicense,
}

/// <summary>Asks a running installation's server for its license, the way an operator would with <c>docker compose exec</c>.</summary>
internal static class ServerLicense
{
    /// <summary>The command, after <c>docker compose</c>, run in the installation folder.</summary>
    public static readonly string[] Command = { "exec", "-T", "server", "dotnet", "Queuey.Server.dll", "license", "--format", "json" };

    /// <summary>
    /// <see cref="Command"/>, with the server told to judge the file at <paramref name="licensePath"/> in its container
    /// instead of the one it uses (<c>License__Path</c>); <see cref="Command"/> itself when it is null.
    /// </summary>
    public static string[] CommandFor(string? licensePath)
        => licensePath is null
            ? Command
            : new[] { "exec", "-T", "-e", $"License__Path={licensePath}" }.Concat(Command.Skip(2)).ToArray();

    /// <summary>How long the server gets to answer. A seam: a test does not wait that long.</summary>
    internal static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The license of the installation in <paramref name="folder"/>, whose server runs. Never throws for what the server
    /// answers or fails to answer: that becomes <see cref="LicenseAnswer.Unavailable"/>. Only <paramref name="ct"/> cancels.
    /// </summary>
    public static Task<LicenseAnswer> ReadAsync(ServerFolder folder, CancellationToken ct) => ReadAsync(folder, licensePath: null, ct);

    /// <summary>
    /// As <see cref="ReadAsync(ServerFolder, CancellationToken)"/>, with the server judging the file at
    /// <paramref name="licensePath"/> in its container, when there is one, instead of the one it uses.
    /// </summary>
    public static async Task<LicenseAnswer> ReadAsync(ServerFolder folder, string? licensePath, CancellationToken ct)
    {
        // Lisensen er tillegg til status, aldri en grunn til at status feiler (steg 1.3). Kommandoen bygger hele
        // serveren for å lese databasen, så den får en egen frist i stedet for å la status henge.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        DockerResult result;
        try
        {
            result = await ServerDocker.ComposeAsync(folder.Path, deadline.Token, CommandFor(licensePath));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return LicenseAnswer.Missing(string.Create(CultureInfo.InvariantCulture,
                $"not read: the server did not answer within {Timeout.TotalSeconds:0.#} seconds."), LicenseAnswerProblem.TimedOut);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return LicenseAnswer.Missing($"not read: docker compose exec failed. {Text.Line(ex.Message)}", LicenseAnswerProblem.Failed);
        }

        // En server fra før lisenskommandoen svarer «Unknown command 'license'» med 2; 2 er også et valg den ikke kjenner.
        if (result.ExitCode == 2)
            return LicenseAnswer.Missing("not available from this server version.", LicenseAnswerProblem.OlderServer);
        if (result.ExitCode != 0)
            return LicenseAnswer.Missing(ServerDocker.Detail(result) is { } detail
                ? $"not read. {detail}"
                : $"not read: the license command ended with {result.ExitCode}.", LicenseAnswerProblem.Failed);
        return Parse(result.Stdout);
    }

    /// <summary>The server's stdout read as a license, or why it is not one.</summary>
    public static LicenseAnswer Parse(string stdout)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(stdout);
            JsonElement json = document.RootElement.Clone();
            if (json.ValueKind == JsonValueKind.Object
                && json.Deserialize<InstallationLicense>(Web) is { Plan.Length: > 0, State.Length: > 0 } license)
                return new LicenseAnswer(json, license, null);
        }
        catch (JsonException)
        {
        }
        return LicenseAnswer.Missing("not read: the server's answer is not a license.", LicenseAnswerProblem.NotALicense);
    }
}
