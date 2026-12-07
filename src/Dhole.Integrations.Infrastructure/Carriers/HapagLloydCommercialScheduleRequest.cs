using System.Globalization;
using System.Text.RegularExpressions;

namespace Dhole.Integrations.Infrastructure.Carriers;

// Hapag-Lloyd DCSA Commercial Schedules 1.0.2. Request factory only.
public static class HapagLloydCommercialScheduleRequest
{
    public static HttpRequestMessage Routes(string receipt, string delivery, string clientId, string clientSecret,
        DateOnly? departureStart = null, DateOnly? departureEnd = null, int? maxTranshipment = null, int? limit = null)
    {
        CheckLocode(receipt); CheckLocode(delivery);
        if (departureStart.HasValue && departureEnd.HasValue && departureStart.Value > departureEnd.Value)
            throw new ArgumentException("Invalid departure range.");
        if (maxTranshipment is < 0 || limit is < 1) throw new ArgumentOutOfRangeException();
        var fields = new List<(string, string)> { ("placeOfReceipt", receipt), ("placeOfDelivery", delivery) };
        if (departureStart is DateOnly start) fields.Add(("departureStartDate", start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        if (departureEnd is DateOnly end) fields.Add(("departureEndDate", end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        if (maxTranshipment is int stops) fields.Add(("maxTranshipment", stops.ToString(CultureInfo.InvariantCulture)));
        if (limit is int size) fields.Add(("limit", size.ToString(CultureInfo.InvariantCulture)));
        return Create("point-to-point-routes", fields, clientId, clientSecret);
    }

    public static HttpRequestMessage VesselByPort(string locode, string clientId, string clientSecret)
    {
        CheckLocode(locode);
        return Create("vessel-schedules", [("UNLocationCode", locode)], clientId, clientSecret);
    }

    public static HttpRequestMessage NextPage(bool vesselSchedule, string cursor, string clientId, string clientSecret)
    {
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 1024 || cursor.Any(char.IsControl))
            throw new ArgumentException("Invalid cursor.", nameof(cursor));
        return Create(vesselSchedule ? "vessel-schedules" : "point-to-point-routes", [("cursor", cursor)], clientId, clientSecret);
    }

    private static void CheckLocode(string locode)
    {
        if (locode is null || !Regex.IsMatch(locode, @"\A[A-Z]{2}[A-Z2-9]{3}\z"))
            throw new ArgumentException("Invalid UN/LOCODE.", nameof(locode));
    }

    private static HttpRequestMessage Create(string path, IEnumerable<(string Key, string Value)> fields,
        string clientId, string clientSecret)
    {
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(clientSecret) || clientSecret.Any(char.IsControl))
            throw new ArgumentException("Invalid carrier credentials.");
        var query = string.Join("&", fields.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value)));
        var request = new HttpRequestMessage(HttpMethod.Get, "https://api.hlag.com/hlag/external/v1/" + path + "?" + query);
        try
        {
            request.Headers.Add("X-IBM-Client-Id", clientId);
            request.Headers.Add("X-IBM-Client-Secret", clientSecret);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Add("API-Version", "1");
            return request;
        }
        catch { request.Dispose(); throw; }
    }
}
