using System.Text.Json;
using Funcky.Monads;

namespace Pulsas.TrafficGenerator.Simulation;

// Development-only view of synthetic observer status. This is not live presence.
public record SimulatedObserverStatus(
    string PublicKey,
    string Name,
    string Model,
    string FirmwareVersion,
    string Region,
    DateTimeOffset Timestamp,
    string State
);

public union SimulatedStatusUpdate(SimulatedStatusUpdate.Accepted, SimulatedStatusUpdate.Rejected)
{
    public record Accepted(SimulatedObserverStatus Observer);

    public record Rejected(SimulatedStatusRejectionKind Kind, string? Detail = null);
}

public enum SimulatedStatusRejectionKind
{
    Topic,
    Payload,
    Identity,
    State,
    Timestamp,
    Future,
    Duplicate,
    Older,
    Capacity,
}

internal record SimulatedStatusReport(
    string PublicKey,
    string Name,
    string Model,
    string FirmwareVersion,
    string Region,
    DateTimeOffset Timestamp,
    bool Online
);

// Accepts only the exact ObserverReports.Status shape on the simulated namespace.
internal static class SimulatedStatusReportParser
{
    internal const int MaximumPayloadBytes = 4096;
    internal static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);
    private const int PublicKeyLength = 64;
    private const int MaximumNameLength = 128;
    private const int MaximumModelLength = 64;
    private const int MaximumFirmwareLength = 64;

    internal static Either<SimulatedStatusUpdate.Rejected, SimulatedStatusReport> Parse(
        string topic,
        byte[] payload,
        string region,
        DateTimeOffset now
    )
    {
        var parts = topic.Split('/');
        if (
            parts.Length != 5
            || parts[0] != "pulsas"
            || parts[1] != "simulation"
            || parts[2] != region
            || parts[4] != "status"
        )
        {
            return Reject(SimulatedStatusRejectionKind.Topic, "namespace");
        }

        var publicKey = parts[3];
        if (publicKey.Length != PublicKeyLength || !publicKey.All(IsLowerHexDigit))
        {
            return Reject(SimulatedStatusRejectionKind.Identity, "publicKey");
        }

        if (payload.Length is 0 or > MaximumPayloadBytes)
        {
            return Reject(SimulatedStatusRejectionKind.Payload, "size");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            return Reject(SimulatedStatusRejectionKind.Payload, "json");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Reject(SimulatedStatusRejectionKind.Payload, "json");
            }

            if (
                !root.TryGetProperty("status", out var statusElement)
                || statusElement.ValueKind != JsonValueKind.String
            )
            {
                return Reject(SimulatedStatusRejectionKind.Payload, "status");
            }

            var status = statusElement.GetString()!;
            if (status is not ("online" or "offline"))
            {
                return Reject(SimulatedStatusRejectionKind.State, "status");
            }

            if (ReadText(root, "origin", MaximumNameLength) is not { } name)
            {
                return Reject(SimulatedStatusRejectionKind.Payload, "origin");
            }

            if (ReadText(root, "origin_id", PublicKeyLength) is not { } originId)
            {
                return Reject(SimulatedStatusRejectionKind.Payload, "origin_id");
            }

            if (ReadText(root, "model", MaximumModelLength) is not { } model)
            {
                return Reject(SimulatedStatusRejectionKind.Payload, "model");
            }

            if (ReadText(root, "firmware_version", MaximumFirmwareLength) is not { } firmware)
            {
                return Reject(SimulatedStatusRejectionKind.Payload, "firmware_version");
            }

            if (
                !root.TryGetProperty("timestamp", out var timestampElement)
                || timestampElement.ValueKind != JsonValueKind.String
                || !timestampElement.TryGetDateTimeOffset(out var timestamp)
            )
            {
                return Reject(SimulatedStatusRejectionKind.Timestamp, "timestamp");
            }

            if (originId != publicKey)
            {
                return Reject(SimulatedStatusRejectionKind.Identity, "origin_id");
            }

            if (timestamp > now + FutureTolerance)
            {
                return Reject(SimulatedStatusRejectionKind.Future, "timestamp");
            }

            return new SimulatedStatusReport(
                publicKey,
                name,
                model,
                firmware,
                region,
                timestamp,
                status == "online"
            );
        }
    }

    private static string? ReadText(JsonElement root, string property, int maximumLength) =>
        root.TryGetProperty(property, out var element)
        && element.ValueKind == JsonValueKind.String
        && element.GetString() is { } value
        && value.Length > 0
        && value.Length <= maximumLength
        && !string.IsNullOrWhiteSpace(value)
        && !value.Any(char.IsControl)
            ? value
            : null;

    private static bool IsLowerHexDigit(char value) =>
        char.IsAsciiDigit(value) || value is >= 'a' and <= 'f';

    private static Either<SimulatedStatusUpdate.Rejected, SimulatedStatusReport> Reject(
        SimulatedStatusRejectionKind kind,
        string detail
    ) => Either<SimulatedStatusUpdate.Rejected, SimulatedStatusReport>.Left(new(kind, detail));
}
