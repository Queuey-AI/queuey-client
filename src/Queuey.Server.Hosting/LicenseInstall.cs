using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Queuey.Server.Hosting;

/// <summary>What became of a license file offered to an installation.</summary>
internal enum LicenseInstallOutcome
{
    /// <summary>The server accepted it, and it is the installation's license file now.</summary>
    Installed,

    /// <summary>The server judged it and does not accept it for this installation. The license file is as it was.</summary>
    Refused,

    /// <summary>
    /// The server did not judge it: an older server, an answer that is not a license or is about another license, no answer.
    /// Nothing changed.
    /// </summary>
    NotChecked,

    /// <summary>The server is not running, so nothing judged it. Nothing changed.</summary>
    ServerNotRunning,
}

/// <summary>What <see cref="LicenseFile.InstallAsync"/> did.</summary>
/// <param name="Outcome">Whether the file was installed, and if not, why.</param>
/// <param name="Answer">The server's judgement of the offered file; for <see cref="LicenseInstallOutcome.NotChecked"/>, why there is none.</param>
/// <param name="Path">The installation's license file on this machine, whether or not it was replaced.</param>
internal sealed record LicenseInstallResult(LicenseInstallOutcome Outcome, LicenseAnswer Answer, string Path);

/// <summary>
/// The installation's license file, <c>license/queuey.license</c> in the folder, which the package mounts read-only in the server
/// container as <c>/etc/queuey/license</c>. The server looks at that file's time and size every minute and takes a new one
/// into use without a restart.
/// </summary>
internal static class LicenseFile
{
    /// <summary>The folder of the license, in the installation folder.</summary>
    public const string Folder = "license";

    /// <summary>The license file's name, the one the server reads.</summary>
    public const string Name = "queuey.license";

    /// <summary>Where a file waits while the server judges it. The server reads only <see cref="Name"/>, so it never takes this one.</summary>
    public const string CandidateName = "queuey.license.candidate";

    /// <summary>Where the package mounts <see cref="Folder"/> in the server container.</summary>
    public const string FolderInContainer = "/etc/queuey/license";

    /// <summary>The largest file taken as a license. A license is a few kilobytes.</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>The installation's license file on this machine.</summary>
    public static string PathIn(ServerFolder folder) => System.IO.Path.Combine(folder.File(Folder), Name);

    /// <summary>
    /// The license in <paramref name="text"/>: a compact JWS, three base64url parts separated by dots, with the blanks and line
    /// breaks around it trimmed. Null when the text is not formed as one. The signature is the server's to check.
    /// </summary>
    public static string? AsCompactJws(string text)
    {
        string token = text.Trim();
        string[] parts = token.Split('.');
        return parts.Length == 3 && parts.All(p => p.Length > 0 && p.All(IsBase64Url)) ? token : null;

        static bool IsBase64Url(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_';
    }

    /// <summary>
    /// Offers <paramref name="license"/> (a compact JWS, as <see cref="AsCompactJws"/> gives it) to the installation in
    /// <paramref name="folder"/>: the running server judges it first, and only a license it accepts for this installation
    /// replaces the license file, in one rename. Anything else leaves the license file as it was. The file waiting to be
    /// judged is removed in every case, also when <paramref name="ct"/> cancels or something throws.
    /// </summary>
    public static async Task<LicenseInstallResult> InstallAsync(ServerFolder folder, string license, CancellationToken ct)
    {
        string target = PathIn(folder);

        // Lisensen sjekkes av serveren, aldri av oss (CLI-en har ingen nøkler). Kjører den ikke, installeres ingenting usjekket.
        if (!(await Installation.ServicesAsync(folder, ct)).Any(s => s.Service == "server" && s.Running))
            return new LicenseInstallResult(LicenseInstallOutcome.ServerNotRunning,
                LicenseAnswer.Missing("not read, because the server is not running."), target);

        string directory = folder.File(Folder);
        string candidate = System.IO.Path.Combine(directory, CandidateName);
        Directory.CreateDirectory(directory);
        try
        {
            // En kandidat fra en kjøring som ble drept, står kanskje igjen; den erstattes.
            File.Delete(candidate);
            File.WriteAllText(candidate, license);
            // Serveren leser filen som sin egen bruker i containeren. Med en streng umask ville den blitt 0600 og uleselig
            // der på Linux; mappen rundt slipper bare denne brukeren inn.
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(candidate, ServerFolder.ReadableInContainers);

            // Serveren dømmer kandidaten med License__Path pekt på den, mens filen den bruker står urørt ved siden av.
            LicenseAnswer answer = await ServerLicense.ReadAsync(folder, $"{FolderInContainer}/{CandidateName}", ct);
            if (answer.License is null)
                return new LicenseInstallResult(LicenseInstallOutcome.NotChecked, answer, target);
            if (answer.License.LicenseId is null)
                return new LicenseInstallResult(LicenseInstallOutcome.Refused, answer, target);
            // Svaret må gjelde filen som ble tilbudt. En server som ikke leser lisensen der License__Path peker, dømmer den
            // lisensen den har, og da har ingen sjekket kandidaten. Uten dette ville en god lisens bli byttet mot en usjekket fil.
            if (!IsJudgementOf(answer.License, license))
                return new LicenseInstallResult(LicenseInstallOutcome.NotChecked,
                    answer with { Problem = LicenseAnswerProblem.AnotherLicense }, target);

            // Rename i samme mappe: serveren ser enten den gamle filen eller den nye, aldri en halvskrevet.
            File.Move(candidate, target, overwrite: true);
            return new LicenseInstallResult(LicenseInstallOutcome.Installed, answer, target);
        }
        finally
        {
            TryDelete(candidate);
        }
    }

    /// <summary>
    /// Whether <paramref name="judged"/> is the server's judgement of <paramref name="license"/>: the same license id, and the
    /// same expiry when the license states one. The license's claims are read here without its signature being checked,
    /// which is the server's to do; they only say which license the answer has to be about.
    /// </summary>
    internal static bool IsJudgementOf(InstallationLicense judged, string license)
    {
        try
        {
            string body = license.Split('.')[1].Replace('-', '+').Replace('_', '/');
            using JsonDocument claims = JsonDocument.Parse(Convert.FromBase64String(body.PadRight(body.Length + (4 - body.Length % 4) % 4, '=')));
            JsonElement root = claims.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("sub", out JsonElement subject) || subject.ValueKind != JsonValueKind.String
                || subject.GetString() != judged.LicenseId)
                return false;
            return !root.TryGetProperty("exp", out JsonElement expires)
                   || (expires.ValueKind == JsonValueKind.Number && expires.TryGetInt64(out long seconds)
                       && judged.ExpiresAt?.ToUnixTimeSeconds() == seconds);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (System.UnauthorizedAccessException) { }
    }
}
