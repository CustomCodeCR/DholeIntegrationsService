using System.Net.Http;
namespace Dhole.Integrations.Infrastructure.Carriers;

public enum TrackingReferenceKind { Booking, BillOfLading, Equipment }

// Candidate only: not registered with DI or connected to a production transport.
// Confirm endpoint and IBM credential headers against the subscribed OpenAPI before use.
public static class HapagLloydTrackingRequest
{
    public static HttpRequestMessage Create(TrackingReferenceKind kind, string reference,
        string clientId, string clientSecret, string? cursor = null)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 100 || reference.Any(char.IsControl))
            throw new ArgumentException("Invalid tracking reference.", nameof(reference));
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 512 || clientId.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(clientSecret) || clientSecret.Length > 2048 || clientSecret.Any(char.IsControl))
            throw new ArgumentException("Invalid carrier credentials.");
        if (cursor is not null && (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 2048 || cursor.Any(char.IsControl)))
            throw new ArgumentException("Invalid pagination cursor.", nameof(cursor));
        var parameter = kind switch
        {
            TrackingReferenceKind.Booking => "carrierBookingReference",
            TrackingReferenceKind.BillOfLading => "transportDocumentReference",
            TrackingReferenceKind.Equipment => "equipmentReference",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var uri = "https://api.hlag.com/hlag/external/v2/events?" + parameter + "=" +
            Uri.EscapeDataString(reference.Trim());
        if (cursor is not null) uri += "&cursor=" + Uri.EscapeDataString(cursor);
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        try
        {
            request.Headers.Add("X-IBM-Client-Id", clientId);
            request.Headers.Add("X-IBM-Client-Secret", clientSecret);
            request.Headers.Accept.ParseAdd("application/json");
            return request;
        }
        catch { request.Dispose(); throw; }
    }
}
