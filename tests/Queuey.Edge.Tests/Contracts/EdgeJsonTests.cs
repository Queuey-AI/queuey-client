using System.Text.Json;
using Queuey.Client;

namespace Queuey.Edge.Tests.Contracts;

/// <summary>
/// Edge serialiserer med sin egen kopi av Queuey.Client sine JSON-innstillinger (1.0.0, 2026-12-02: QueueyJson ble intern,
/// og Edge skal ikke lene seg på interne deler av en annen pakke). En hendelse skal se lik ut uansett hvilken pakke som
/// publiserte den, så kopien må holdes lik.
/// </summary>
public class EdgeJsonTests
{
    private sealed record Reading(string DeviceId, double? Temperature, string? Note, DateTimeOffset At);

    [Fact]
    public void Edge_writes_a_payload_exactly_as_Queuey_Client_does()
    {
        var reading = new Reading("dev-1", 21.5, null, new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));

        string edge = JsonSerializer.Serialize(reading, EdgeJson.Options);

        Assert.Equal(JsonSerializer.Serialize(reading, QueueyJson.Options), edge);
        Assert.Equal("""{"deviceId":"dev-1","temperature":21.5,"at":"2026-12-02T10:00:00+00:00"}""", edge);
    }

    [Fact]
    public void Edge_has_the_same_settings_as_Queuey_Client()
    {
        Assert.Equal(QueueyJson.Options.PropertyNamingPolicy, EdgeJson.Options.PropertyNamingPolicy);
        Assert.Equal(QueueyJson.Options.DefaultIgnoreCondition, EdgeJson.Options.DefaultIgnoreCondition);
        Assert.Equal(QueueyJson.Options.PropertyNameCaseInsensitive, EdgeJson.Options.PropertyNameCaseInsensitive);
        Assert.Equal(QueueyJson.Options.NumberHandling, EdgeJson.Options.NumberHandling);
        Assert.Equal(QueueyJson.Options.Converters.Count, EdgeJson.Options.Converters.Count);
    }
}
