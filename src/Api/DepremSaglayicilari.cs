using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Deprem.Application;

/// <summary>AFAD Deprem Dairesi'nin güncel JSON olay servisi.</summary>
public sealed class AfadSaglayici(IHttpClientFactory clients) : IOlaySaglayici
{
    public string Ad => "AFAD";

    public async IAsyncEnumerable<Olay> Oku(
        DateTimeOffset baslangic,
        [EnumeratorCancellation] CancellationToken iptal)
    {
        var bitis = DateTimeOffset.UtcNow;
        var query = string.Join("&", new Dictionary<string, string>
        {
            ["start"] = baslangic.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            ["end"] = bitis.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            ["minlat"] = "36",
            ["maxlat"] = "42",
            ["minlon"] = "26",
            ["maxlon"] = "45",
            ["minmag"] = "1",
            ["limit"] = "1000",
            ["orderby"] = "timedesc",
            ["format"] = "json"
        }.Select(x => $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));

        var client = clients.CreateClient("AFAD");
        using var response = await client.GetAsync(
            $"apigateway/deprem/apiv2/event/filter?{query}",
            HttpCompletionOption.ResponseHeadersRead, iptal);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(iptal);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: iptal);

        if (json.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("AFAD yanıtı beklenen JSON dizi biçiminde değil.");

        foreach (var item in json.RootElement.EnumerateArray())
        {
            iptal.ThrowIfCancellationRequested();
            var id = Metin(item, "eventID");
            var yer = Metin(item, "location");
            var tur = Metin(item, "type") ?? "ML";
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(yer) ||
                !Sayi(item, "magnitude", out var buyukluk) ||
                !Sayi(item, "depth", out var derinlik) ||
                !Sayi(item, "latitude", out var enlem) ||
                !Sayi(item, "longitude", out var boylam) ||
                !Tarih(item, "date", out var zaman) || !GirdiGecerli(buyukluk, derinlik, enlem, boylam))
                continue;

            yield return new Olay(
                new Girdi(buyukluk, derinlik, "TR"),
                tur,
                enlem,
                boylam,
                Kisa(yer, 250),
                zaman,
                Ad,
                Kisa(id, 100));
        }
    }

    private static bool GirdiGecerli(double m, double h, double lat, double lon) =>
        double.IsFinite(m) && m is >= -2 and <= 10 &&
        double.IsFinite(h) && h is > 0 and <= 800 &&
        double.IsFinite(lat) && lat is >= -90 and <= 90 &&
        double.IsFinite(lon) && lon is >= -180 and <= 180;

    private static string? Metin(JsonElement o, string ad)
    {
        if (!o.TryGetProperty(ad, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
    }

    private static bool Sayi(JsonElement o, string ad, out double deger) =>
        double.TryParse(Metin(o, ad), NumberStyles.Float, CultureInfo.InvariantCulture, out deger);

    private static bool Tarih(JsonElement o, string ad, out DateTimeOffset deger) =>
        DateTimeOffset.TryParse(Metin(o, ad), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out deger);

    private static string Kisa(string s, int uzunluk) => s.Length <= uzunluk ? s : s[..uzunluk];
}

/// <summary>USGS ComCat FDSN Event Web Service GeoJSON sağlayıcısı.</summary>
public sealed class UsgsSaglayici(IHttpClientFactory clients) : IOlaySaglayici
{
    public string Ad => "USGS";

    public async IAsyncEnumerable<Olay> Oku(
        DateTimeOffset baslangic,
        [EnumeratorCancellation] CancellationToken iptal)
    {
        var bitis = DateTimeOffset.UtcNow;
        var query = string.Join("&", new Dictionary<string, string>
        {
            ["format"] = "geojson",
            ["starttime"] = baslangic.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            ["endtime"] = bitis.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
            ["minlatitude"] = "35.5",
            ["maxlatitude"] = "42.5",
            ["minlongitude"] = "25",
            ["maxlongitude"] = "45.5",
            ["minmagnitude"] = "1",
            ["limit"] = "2000",
            ["orderby"] = "time",
            ["eventtype"] = "earthquake"
        }.Select(x => $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));

        var client = clients.CreateClient("USGS");
        using var response = await client.GetAsync(
            $"fdsnws/event/1/query?{query}",
            HttpCompletionOption.ResponseHeadersRead, iptal);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(iptal);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: iptal);

        if (!json.RootElement.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
            throw new JsonException("USGS yanıtında GeoJSON features dizisi bulunamadı.");

        foreach (var feature in features.EnumerateArray())
        {
            iptal.ThrowIfCancellationRequested();
            var id = Metin(feature, "id");
            if (!feature.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object ||
                !feature.TryGetProperty("geometry", out var geometry) || geometry.ValueKind != JsonValueKind.Object ||
                !geometry.TryGetProperty("coordinates", out var coordinates) ||
                coordinates.ValueKind != JsonValueKind.Array || coordinates.GetArrayLength() < 3 ||
                string.IsNullOrWhiteSpace(id) ||
                !Sayi(props, "mag", out var buyukluk) ||
                !Sayi(coordinates[2], out var derinlik) ||
                !Sayi(coordinates[1], out var enlem) ||
                !Sayi(coordinates[0], out var boylam) ||
                !TarihMs(props, "time", out var zaman) ||
                !GirdiGecerli(buyukluk, derinlik, enlem, boylam))
                continue;

            var yer = Metin(props, "place");
            if (string.IsNullOrWhiteSpace(yer)) yer = "Konum bilgisi yok";
            var tur = Metin(props, "magType") ?? "M";
            yield return new Olay(
                new Girdi(buyukluk, derinlik, "TR"),
                tur,
                enlem,
                boylam,
                Kisa(yer, 250),
                zaman,
                Ad,
                Kisa(id, 100));
        }
    }

    private static bool GirdiGecerli(double m, double h, double lat, double lon) =>
        double.IsFinite(m) && m is >= -2 and <= 10 &&
        double.IsFinite(h) && h is > 0 and <= 800 &&
        double.IsFinite(lat) && lat is >= -90 and <= 90 &&
        double.IsFinite(lon) && lon is >= -180 and <= 180;

    private static string? Metin(JsonElement o, string ad)
    {
        if (!o.TryGetProperty(ad, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
    }

    private static bool Sayi(JsonElement o, string ad, out double deger)
    {
        deger = default;
        return o.TryGetProperty(ad, out var v) && Sayi(v, out deger);
    }

    private static bool Sayi(JsonElement v, out double deger)
    {
        if (v.ValueKind == JsonValueKind.Number) return v.TryGetDouble(out deger);
        return double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out deger);
    }

    private static bool TarihMs(JsonElement o, string ad, out DateTimeOffset deger)
    {
        deger = default;
        if (!o.TryGetProperty(ad, out var v) || !v.TryGetInt64(out var millis)) return false;
        try
        {
            deger = DateTimeOffset.FromUnixTimeMilliseconds(millis);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static string Kisa(string s, int uzunluk) => s.Length <= uzunluk ? s : s[..uzunluk];
}
