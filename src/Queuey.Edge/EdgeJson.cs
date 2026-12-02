using System.Text.Json;
using System.Text.Json.Serialization;

namespace Queuey.Edge;

/// <summary>
/// The JSON options Edge serializes payloads and its local endpoint's answers with: the same as Queuey.Client's
/// (camelCase, nulls omitted on write), so an event reads the same whichever package published it.
/// </summary>
// 1.0.0 (2026-12-02): QueueyJson i Queuey.Client ble intern (en offentlig, foranderlig JsonSerializerOptions kunne endres
// av hvem som helst før første bruk). Edge får sin egen kopi heller enn InternalsVisibleTo mot Client: en Edge-versjon skal
// ikke avhenge av interne deler av en Client-versjon den ikke ble bygget med. Hold innstillingene like QueueyJson sine.
internal static class EdgeJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
