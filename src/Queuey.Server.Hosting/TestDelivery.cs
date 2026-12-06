using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Queuey.Client;

namespace Queuey.Server.Hosting;

/// <summary>
/// What the test delivery did: the event, where it went, and how long from the ingress to the receiver.
/// <paramref name="StillDelivering"/> is why the queue could not be set to log only afterwards, or null when it was.
/// </summary>
internal sealed record TestDeliveryResult(string EventId, string Workspace, string Queue, TimeSpan Took, string? StillDelivering = null);

/// <summary>
/// The test delivery <c>queuey server start</c> ends with: one event in through the installation's ingress, the way a
/// producer sends it, and out to a receiver this CLI runs on this machine, the way a developer's own receiver gets it.
/// It uses the installation's key (<see cref="AppKey"/>), which may change the workspace's queues, and makes the queue
/// <c>server-test</c> the first time. The queue delivers only during the test: it is set to deliver
/// before its address is set, and to log only once the receiver has the event, because the receiver stops with the test.
/// That the receiver got the event, with the test's nonce, is the proof: the key may not read stored events from the API,
/// so the test does not ask Queuey for the event's status. A test that fails leaves the queue delivering, as it was when it failed. A frozen
/// installation refuses the changes the test starts with (<see cref="FrozenCode"/>), so nothing is sent; the caller says
/// the test was skipped.
/// </summary>
internal static class TestDelivery
{
    public const string QueueName = "server-test";

    /// <summary>The API's error code when the installation is frozen and refuses every change.</summary>
    public const string FrozenCode = "installation_frozen";

    /// <summary>
    /// The API's error code for a change to an archived queue, and the code the test fails with when the queue
    /// <c>server-test</c> is there only archived: nothing is sent, and the caller says the test was skipped.
    /// </summary>
    public const string ArchivedCode = "queue_archived";
    private const int DeliverMode = 3;      // QueueMode.Deliver
    private const int LogOnlyMode = 1;      // QueueMode.LogOnly

    /// <summary>How long to wait for the event at the receiver. A seam: the tests do not wait a minute.</summary>
    internal static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Whether this machine runs Linux. A seam: the tests run on every system.</summary>
    internal static Func<bool> IsLinux { get; set; } = OperatingSystem.IsLinux;

    /// <summary>Whether an address belongs to one of this machine's network interfaces. A seam, as <see cref="IsLinux"/>.</summary>
    internal static Func<IPAddress, bool> IsOnThisMachine { get; set; } = address =>
        NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Any(unicast => unicast.Address.Equals(address));

    /// <summary>
    /// The address on this machine that the installation's containers reach as <c>host.docker.internal</c>, for the
    /// receiver to listen on. Docker Desktop forwards the name to this machine's loopback interface. Docker Engine on
    /// Linux resolves it to the Docker bridge's address on this machine (the <c>host-gateway</c> of the override), which
    /// a listener on 127.0.0.1 does not hear: there the receiver listens on that address, which this machine and its
    /// containers reach, and nothing outside it.
    /// </summary>
    // Funnet 2026-12-02 i første kjøring på en ren Linux-runner: installasjonen startet, og testeventet nådde aldri fram.
    internal static async Task<IPAddress> AddressContainersReachAsync(ServerFolder folder, CancellationToken ct)
    {
        if (!IsLinux())
            return IPAddress.Loopback;
        try
        {
            // Serveren selv sier hva navnet peker på, så en egen host-gateway-ip i Docker-oppsettet også blir riktig.
            DockerResult asked = await ServerDocker.ComposeAsync(folder.Path, ct, "exec", "-T", "server", "getent", "hosts", "host.docker.internal");
            string first = asked.Stdout.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (asked.ExitCode == 0 && IPAddress.TryParse(first, out IPAddress? address) && IsOnThisMachine(address))
                return address;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
        // Docker Desktop på Linux sender navnet til loopback som på macOS, og et svar vi ikke forstår, endrer ingenting.
        return IPAddress.Loopback;
    }

    /// <summary>Runs the test in the workspace of <paramref name="key"/>, with that key.</summary>
    /// <param name="delivering">
    /// Called once the queue is set to deliver, before the event is sent: the changes a frozen installation or an archived
    /// queue refuses are behind it, and the wait for the receiver is ahead.
    /// </param>
    // CLI-en skriver framdriftslinjen her, ikke før testen: en test som hoppes over, får da én linje som sier det.
    // Bare kall nøkkelen har lov til: køene listes og lages med arbeidsområdet i ruten eller kroppen, aldri GET /tenants
    // eller POST /queues, der API-et svarer 403 til en nøkkel for ett arbeidsområde fordi de spør om hele lisensen.
    // GET /events/{q}/{id} krever retten til å lese eventer, som nøkkelen ikke har. Avgjort 2026-12-05 å ikke gi den den
    // retten: statusen trengs bare til ett ord i rapportlinjen, og mottakeren som fikk noncen, beviser leveringen bedre.
    public static async Task<TestDeliveryResult> RunAsync(ServerFolder folder, AppKeyRecord key, HttpClient http, CancellationToken ct,
        Action? delivering = null)
    {
        LocalPorts ports = folder.Ports;
        LocalApi api = LocalApi.WithKey(http, ports.ApiUrl, key);
        string tenant = key.Tenant;
        string queue = await QueueAsync(api, tenant, ct);
        // Hver gang, ikke bare når køen lages: den forrige testen satte den til LogOnly, og en kø fra før kan stå hvor som helst.
        (await api.SendAsync(HttpMethod.Patch, $"/queues/{queue}", new { mode = DeliverMode }, ct)).Dispose();
        delivering?.Invoke();

        using var receiver = Receiver.Start(await AddressContainersReachAsync(folder, ct));
        string nonce = ServerFolder.RandomHex(12);
        (await api.SendAsync(HttpMethod.Patch, $"/queues/{queue}/delivery", new { url = $"http://host.docker.internal:{receiver.Port}/{nonce}" }, ct)).Dispose();

        var clock = Stopwatch.StartNew();
        using var sent = await http.PostAsync($"{ports.IngressUrl}/events/{tenant}/{QueueName}",
            LocalApi.Json(new { test = "queuey server start", nonce }), ct);
        string sentBody = await sent.Content.ReadAsStringAsync(ct);
        if (sent.StatusCode != HttpStatusCode.Accepted)
            throw new QueueyException($"The ingress did not take the test event ({(int)sent.StatusCode}): {LocalDeveloper.Short(sentBody)}");
        string eventId = JsonDocument.Parse(sentBody).RootElement.GetProperty("eventId").GetString()!;

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(Timeout);
        try
        {
            await receiver.WaitForAsync("/" + nonce, nonce, wait.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new QueueyException(
                $"The test event {eventId} was taken in, but did not reach the receiver on this machine within {Timeout.TotalSeconds:0} s.")
            {
                SuggestedAction = $"See why with `queuey server logs server`, or open the queue {QueueName} in the console." +
                                  (IsLinux() ? " On Linux, a firewall that keeps containers from reaching this machine stops the delivery too." : ""),
            };
        }
        TimeSpan took = clock.Elapsed;
        return new TestDeliveryResult(eventId, tenant, queue, took, await SetLogOnlyAsync(api, queue, ct));
    }

    // Mottakeren stopper med testen. I Deliver ville køen holdt neste event for en adresse ingen lytter på, og probet den
    // til noen svarer (funnet 2026-12-04). LogOnly tar imot og logger uten å levere, og workeren gjør det som venter, til
    // Logged neste gang den kjører køen.
    // Beste forsøk: testen har lyktes, så en feil her feiler ikke start, men den som kaller, sier den.
    private static async Task<string?> SetLogOnlyAsync(LocalApi api, string queue, CancellationToken ct)
    {
        try
        {
            (await api.SendAsync(HttpMethod.Patch, $"/queues/{queue}", new { mode = LogOnlyMode }, ct)).Dispose();
            return null;
        }
        catch (Exception ex) when (ex is QueueyException or HttpRequestException or JsonException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return ex is OperationCanceledException ? "the API did not answer in time" : ex.Message;
        }
    }

    // Køen server-test i arbeidsområdet, laget første gang. Modusen settes av testen selv, hver gang. Lages med PUT /queues
    // (apply), som autoriseres mot arbeidsområdet i kroppen: POST /queues krever hele lisensen, og nøkkelen gjelder ett
    // arbeidsområde. Apply lager køen bare når den mangler, og rører ikke modus eller levering.
    // En arkivert server-test tas ikke tilbake her: arkiveringen var et valg (eller en mindre plan), og ingressen og
    // endringene svarer queue_archived for den. Apply ville funnet den arkiverte på navnet, så testen stopper før noe sendes.
    private static async Task<string> QueueAsync(LocalApi api, string tenant, CancellationToken ct)
    {
        using var queues = await api.GetJsonAsync($"/tenants/{tenant}/queues", ct);
        var named = queues.RootElement.ValueKind == JsonValueKind.Array
            ? queues.RootElement.EnumerateArray().Where(q => LocalWorkspace.Str(q, "displayName") == QueueName).ToList()
            : new List<JsonElement>();
        if (named.FirstOrDefault(q => !Archived(q)) is { ValueKind: JsonValueKind.Object } found)
            return LocalWorkspace.Str(found, "publicId");
        if (named.Count > 0)
            throw new QueueyException($"The queue {QueueName} in workspace {tenant} is archived.", 409, ArchivedCode);

        using var queue = await api.SendAsync(HttpMethod.Put, "/queues", new { tenantPublicId = tenant, displayName = QueueName }, ct);
        return queue.RootElement.GetProperty("publicId").GetString()!;
    }

    private static bool Archived(JsonElement queue)
        => queue.TryGetProperty("archived", out JsonElement archived) && archived.ValueKind == JsonValueKind.True;

    /// <summary>
    /// The receiver: a minimal HTTP/1.1 server on this machine, on a free port, that answers 200 to a request to its one
    /// path with the nonce in the body, and 404 to anything else. It listens on the one address the containers reach as
    /// <c>host.docker.internal</c> (<see cref="AddressContainersReachAsync"/>): the loopback interface under Docker
    /// Desktop, the Docker bridge's address under Docker Engine on Linux. Not <see cref="HttpListener"/>: it matches the
    /// Host header, which is <c>host.docker.internal</c> and not an address it listens on.
    /// </summary>
    internal sealed class Receiver : IDisposable
    {
        private readonly TcpListener _listener;

        // Testeventet er noen titalls byte; mer enn dette leses ikke, så en annen prosess kan ikke fylle minnet.
        private const int MaxBody = 1024 * 1024;

        private Receiver(TcpListener listener)
        {
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        public int Port { get; }

        public static Receiver Start(IPAddress address)
        {
            var listener = new TcpListener(address, 0);
            listener.Start();
            return new Receiver(listener);
        }

        /// <summary>Waits for a request to <paramref name="path"/> whose body holds <paramref name="nonce"/>.</summary>
        public async Task WaitForAsync(string path, string nonce, CancellationToken ct)
        {
            while (true)
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(ct);
                using NetworkStream stream = client.GetStream();
                // Én forbindelse om gangen, så en som ikke sender noe, får ti sekunder før neste slipper til.
                using var perConnection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                perConnection.CancelAfter(TimeSpan.FromSeconds(10));
                string? target;
                string body;
                try
                {
                    (target, body) = await ReadRequestAsync(stream, perConnection.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    continue;
                }
                bool ours = target == path && body.Contains(nonce, StringComparison.Ordinal);
                byte[] answer = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {(ours ? "200 OK" : "404 Not Found")}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(answer, ct);
                if (ours)
                    return;
            }
        }

        // Forespørselslinjen, headerne til den tomme linjen, og en kropp med Content-Length eller chunked.
        private static async Task<(string? Target, string Body)> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new List<byte>();
            var chunk = new byte[8192];
            int headerEnd;
            while ((headerEnd = IndexOf(buffer, "\r\n\r\n"u8.ToArray())) < 0)
            {
                int read = await stream.ReadAsync(chunk, ct);
                if (read == 0 || buffer.Count > 64 * 1024)
                    return (null, "");
                buffer.AddRange(chunk.AsSpan(0, read).ToArray());
            }

            string[] head = Encoding.ASCII.GetString(buffer.GetRange(0, headerEnd).ToArray()).Split("\r\n");
            string? target = head[0].Split(' ') is { Length: >= 2 } parts ? parts[1] : null;
            var headers = head.Skip(1).Select(h => h.Split(':', 2)).Where(h => h.Length == 2)
                .ToDictionary(h => h[0].Trim().ToLowerInvariant(), h => h[1].Trim());
            var body = buffer.GetRange(headerEnd + 4, buffer.Count - headerEnd - 4);

            async Task<bool> More()
            {
                if (body.Count > MaxBody)
                    return false;
                int read = await stream.ReadAsync(chunk, ct);
                if (read > 0) body.AddRange(chunk.AsSpan(0, read).ToArray());
                return read > 0;
            }

            if (headers.TryGetValue("content-length", out string? length) && int.TryParse(length, out int expected))
            {
                if (expected > MaxBody)
                    return (target, "");
                while (body.Count < expected && await More()) { }
                return (target, Encoding.UTF8.GetString(body.Take(expected).ToArray()));
            }
            if (headers.TryGetValue("transfer-encoding", out string? encoding) && encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                // Les til den avsluttende 0-chunken; innholdet holder til å finne nonce-en.
                while (IndexOf(body, "\r\n0\r\n\r\n"u8.ToArray()) < 0 && !StartsWith(body, "0\r\n\r\n"u8.ToArray()) && await More()) { }
                return (target, Encoding.UTF8.GetString(body.ToArray()));
            }
            return (target, Encoding.UTF8.GetString(body.ToArray()));
        }

        private static int IndexOf(List<byte> data, byte[] pattern)
        {
            for (int i = 0; i + pattern.Length <= data.Count; i++)
            {
                int j = 0;
                while (j < pattern.Length && data[i + j] == pattern[j]) j++;
                if (j == pattern.Length) return i;
            }
            return -1;
        }

        private static bool StartsWith(List<byte> data, byte[] prefix) => data.Count >= prefix.Length && IndexOf(data.GetRange(0, prefix.Length), prefix) == 0;

        public void Dispose() => _listener.Stop();
    }
}
