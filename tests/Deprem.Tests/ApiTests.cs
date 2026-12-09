using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using Deprem.Application;
using Deprem.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Deprem.Tests;

public sealed class Sunucu : WebApplicationFactory<Program>, IAsyncLifetime
{
    public string Anahtar { get; } = Guid.NewGuid().ToString("N");
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var sql = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("TEST_SQL")
            ?? @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true");
        sql.InitialCatalog = "DepremTest_" + Guid.NewGuid().ToString("N");
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Deprem"] = sql.ConnectionString,
            ["YonetimAnahtari"] = Anahtar,
            ["DepremSenkron:Etkin"] = "false"
        }));
    }
    public async Task InitializeAsync()
    {
        using var s = Services.CreateScope();
        await s.ServiceProvider.GetRequiredService<Veritabani>().Database.MigrateAsync();
    }
    async Task IAsyncLifetime.DisposeAsync()
    {
        using var s = Services.CreateScope();
        await s.ServiceProvider.GetRequiredService<Veritabani>().Database.EnsureDeletedAsync();
        await DisposeAsync();
    }
}
public class ApiTests(Sunucu app) : IClassFixture<Sunucu>
{
    const string Api = "/api/v1";
    private HttpClient Yonetim()
    {
        var c = app.CreateClient(); c.DefaultRequestHeaders.Add("X-Yonetim-Anahtari", app.Anahtar); return c;
    }
    [Fact]
    public async Task SentetikOlayAkisi()
    {
        using var c = Yonetim();
        var o = new Olay(new(6, 10, "TR"), "Mw", 39, 32, "Sentetik saha", DateTimeOffset.UtcNow, "Sentetik", "test-1");
        var ekle = await c.PostAsJsonAsync(Api + "/depremler", o);
        Assert.Equal(HttpStatusCode.Created, ekle.StatusCode);
        var r = (await ekle.Content.ReadFromJsonAsync<Islem>())!;
        Assert.NotNull(r.UyariId);
        Assert.Equal(8.86, r.Sonuc.Tahmin, 10);
        var ayni = await c.PostAsJsonAsync(Api + "/depremler", o);
        Assert.Equal(HttpStatusCode.Conflict, ayni.StatusCode);
        var yol = Api + "/depremler/" + r.DepremId;
        var tekrar = await c.PutAsJsonAsync(yol, o);
        Assert.Equal(r.UyariId, (await tekrar.Content.ReadFromJsonAsync<Islem>())!.UyariId);
        Assert.Equal(2, (await c.GetFromJsonAsync<Kayit<Hesap>[]>(yol + "/hesaplamalar"))!.Length);
        var uyari = Api + "/uyarilar/" + r.UyariId + "/onay";
        var ilk = await c.PostAsync(uyari, null);
        var ikinci = await c.PostAsync(uyari, null);
        Assert.Equal((await ilk.Content.ReadFromJsonAsync<Kayit<Uyari>>())!.Veri.OnayZamani,
            (await ikinci.Content.ReadFromJsonAsync<Kayit<Uyari>>())!.Veri.OnayZamani);
    }
    [Fact]
    public async Task DepremKataloguAramaFiltreVeSayfalama()
    {
        using var c = Yonetim();
        var simdi = DateTimeOffset.UtcNow;
        var olaylar = new[]
        {
            new Olay(new(2.5, 7, "TR"), "ML", 38, 37, "KatalogTest Göksun Kahramanmaraş", simdi.AddMinutes(-3), "AFAD", "katalog-1"),
            new Olay(new(4.8, 12, "TR"), "ML", 39, 39, "KatalogTest Ovacık Tunceli", simdi.AddMinutes(-2), "USGS", "katalog-2"),
            new Olay(new(6.1, 9, "TR"), "Mw", 38, 38, "KatalogTest Elbistan Kahramanmaraş", simdi.AddMinutes(-1), "AFAD", "katalog-3")
        };

        foreach (var olay in olaylar)
            Assert.Equal(HttpStatusCode.Created, (await c.PostAsJsonAsync(Api + "/depremler", olay)).StatusCode);

        using var sayfa1 = JsonDocument.Parse(await (await c.GetAsync(Api + "/depremler/katalog?arama=KatalogTest&sayfa=1&adet=2")).Content.ReadAsStringAsync());
        Assert.Equal(3, sayfa1.RootElement.GetProperty("toplamKayit").GetInt32());
        Assert.Equal(2, sayfa1.RootElement.GetProperty("kayitlar").GetArrayLength());
        Assert.Equal(2, sayfa1.RootElement.GetProperty("toplamSayfa").GetInt32());

        using var sayfa2 = JsonDocument.Parse(await (await c.GetAsync(Api + "/depremler/katalog?arama=KatalogTest&sayfa=2&adet=2")).Content.ReadAsStringAsync());
        Assert.Equal(1, sayfa2.RootElement.GetProperty("kayitlar").GetArrayLength());

        using var saglayici = JsonDocument.Parse(await (await c.GetAsync(Api + "/depremler/katalog?arama=KatalogTest&saglayici=USGS")).Content.ReadAsStringAsync());
        Assert.Equal(1, saglayici.RootElement.GetProperty("toplamKayit").GetInt32());

        using var arama = JsonDocument.Parse(await (await c.GetAsync(Api + "/depremler/katalog?arama=KatalogTest%20Ovacık")).Content.ReadAsStringAsync());
        Assert.Equal(1, arama.RootElement.GetProperty("toplamKayit").GetInt32());

        using var buyukluk = JsonDocument.Parse(await (await c.GetAsync(Api + "/depremler/katalog?arama=KatalogTest&buyuklukMin=5&buyuklukMax=7")).Content.ReadAsStringAsync());
        Assert.Equal(1, buyukluk.RootElement.GetProperty("toplamKayit").GetInt32());

        Assert.Equal(HttpStatusCode.BadRequest,
            (await c.GetAsync(Api + "/depremler/katalog?buyuklukMin=7&buyuklukMax=5")).StatusCode);
    }

    [Fact]
    public async Task BinaAkisi()
    {
        using var c = Yonetim();
        var y = new Yapi("Sentetik", "Kurgusal saha", "C30", 2000, 4, "Çerçeve", [], null);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync(Api + "/binalar", y with { KatSayisi = 0 })).StatusCode);
        var ekle = await c.PostAsJsonAsync(Api + "/binalar", y);
        var kayit = (await ekle.Content.ReadFromJsonAsync<Kayit<Yapi>>())!;
        var rapor = await c.PostAsync(Api + "/binalar/" + kayit.Id + "/degerlendirmeler", null);
        Assert.Equal("Yetersiz veri", (await rapor.Content.ReadFromJsonAsync<Kayit<Inceleme>>())!.Veri.Durum);
    }
    [Fact]
    public async Task Hatalar()
    {
        using var c = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync(Api + "/depremler", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync(Api + "/hesaplamalar/onizleme", new { derinlikKm = 10, bolge = "TR" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.GetAsync(Api + "/depremler?adet=0")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync(Api + "/depremler/" + Guid.Empty)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/swagger/v1/swagger.json")).StatusCode);
    }
}
