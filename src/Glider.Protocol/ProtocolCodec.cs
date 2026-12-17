using System.Text.Json;
using System.Text.Json.Serialization;

namespace Glider.Protocol;

public static class ProtocolCodec
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static string SerializeClientEvent<TPayload>(string eventType, TPayload payload, string? id = null, double? ts = null)
    {
        if (!ProtocolEventTypes.IsClientToBrain(eventType))
        {
            throw new InvalidOperationException($"Event '{eventType}' is not valid in ClientToBrain direction.");
        }

        var dataElement = JsonSerializer.SerializeToElement(payload, SerializerOptions);
        var envelope = new Envelope
        {
            Type = eventType,
            Id = id,
            Ts = ts,
            Data = dataElement
        };

        return JsonSerializer.Serialize(envelope, SerializerOptions);
    }

    public static Envelope ParseBrainEnvelope(string json)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(json, SerializerOptions)
            ?? throw new JsonException("Empty protocol envelope.");

        if (!ProtocolEventTypes.IsBrainToClient(envelope.Type))
        {
            throw new InvalidOperationException($"Unexpected BrainToClient event type '{envelope.Type}'.");
        }

        if (string.IsNullOrEmpty(envelope.Id) || envelope.Session is null || envelope.Ts is null)
        {
            throw new JsonException($"Brain envelope '{envelope.Type}' missing required id/session/ts.");
        }

        return envelope;
    }

    public static TPayload DeserializeData<TPayload>(Envelope envelope) =>
        envelope.Data.Deserialize<TPayload>(SerializerOptions)
            ?? throw new JsonException($"Null data payload for '{envelope.Type}'.");
}
