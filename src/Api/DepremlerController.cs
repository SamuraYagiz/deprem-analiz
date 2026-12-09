using Deprem.Application;
using Deprem.Domain;
using Deprem.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

[ApiController, Route("api/v1")]
public class DepremlerController(Veritabani db, Katalog katalog, OlayKayitServisi olayKayit) : ControllerBase
{
    [HttpPost("hesaplamalar/onizleme")]
    public Sonuc Onizleme(Girdi g) => katalog.Hesapla(g);

    [HttpGet("bolgeler")]
    public IEnumerable<BolgeBilgisi> Bolgeler() => katalog.Bolgeler.Select(b => new BolgeBilgisi(b.Kod, b.Surum, b.Katsayi, b.Bolen, b.UyariEsigi, Model.Durum));

    [HttpGet("bolgeler/{kod}/siniflar")]
    public IEnumerable<Aralik> Siniflar(string kod) => katalog.Bul(kod).Siniflar;

    [HttpGet("depremler")]
    public async Task<IEnumerable<Kayit<Olay>>> Liste(CancellationToken ct, int sayfa = 1, int adet = 25, string? saglayici = null, bool artan = false)
    {
        var q = db.Depremler.AsNoTracking();
        if (saglayici != null) q = q.Where(x => x.Saglayici == saglayici);
        var s = artan ? q.OrderBy(x => x.OlusZamani).ThenBy(x => x.Id) : q.OrderByDescending(x => x.OlusZamani).ThenBy(x => x.Id);
        return (await s.Skip(Atla(sayfa, adet)).Take(adet).ToListAsync(ct)).Select(x => x.Oku());
    }

    // Katalog için filtrelenebilir ve toplam kayıt bilgisi içeren sayfalı sorgu.
    [HttpGet("depremler/katalog")]
    public async Task<ActionResult<object>> KatalogListe(
        CancellationToken ct,
        int sayfa = 1,
        int adet = 25,
        string? arama = null,
        string? saglayici = null,
        double? buyuklukMin = null,
        double? buyuklukMax = null,
        DateTimeOffset? baslangic = null,
        DateTimeOffset? bitis = null)
    {
        // Sayfa/adet için mevcut API sınırları korunur.
        var atla = Atla(sayfa, adet);

        if (buyuklukMin is < -2 or > 10 || buyuklukMax is < -2 or > 10)
            return BadRequest("Büyüklük filtresi -2 ile 10 arasında olmalıdır.");
        if (buyuklukMin.HasValue && buyuklukMax.HasValue && buyuklukMin.Value > buyuklukMax.Value)
            return BadRequest("En düşük büyüklük en yüksek büyüklükten büyük olamaz.");
        if (baslangic.HasValue && bitis.HasValue && baslangic.Value > bitis.Value)
            return BadRequest("Başlangıç tarihi bitiş tarihinden sonra olamaz.");

        var q = db.Depremler.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(arama))
        {
            var terim = arama.Trim();
            q = q.Where(x => x.Yer.Contains(terim)
                || x.Saglayici.Contains(terim)
                || x.KaynakKimligi.Contains(terim)
                || x.Bolge.Contains(terim)
                || x.BuyuklukTuru.Contains(terim));
        }

        if (!string.IsNullOrWhiteSpace(saglayici))
            q = q.Where(x => x.Saglayici == saglayici.Trim());
        if (buyuklukMin.HasValue)
            q = q.Where(x => x.Buyukluk >= buyuklukMin.Value);
        if (buyuklukMax.HasValue)
            q = q.Where(x => x.Buyukluk <= buyuklukMax.Value);
        if (baslangic.HasValue)
            q = q.Where(x => x.OlusZamani >= baslangic.Value);
        if (bitis.HasValue)
        {
            // Tarih seçiciden gelen bitiş günü dahil edilir.
            var bitisHaric = bitis.Value.AddDays(1);
            q = q.Where(x => x.OlusZamani < bitisHaric);
        }

        var toplamKayit = await q.CountAsync(ct);
        var toplamSayfa = toplamKayit == 0 ? 0 : (int)Math.Ceiling(toplamKayit / (double)adet);
        var kayitlar = (await q
            .OrderByDescending(x => x.OlusZamani)
            .ThenBy(x => x.Id)
            .Skip(atla)
            .Take(adet)
            .ToListAsync(ct))
            .Select(x => x.Oku())
            .ToArray();

        return Ok(new
        {
            kayitlar,
            sayfa,
            adet,
            toplamKayit,
            toplamSayfa
        });
    }

    public static int Atla(int sayfa, int adet) => sayfa is < 1 or > 1000000 || adet is < 1 or > 100
        ? throw new ArgumentException("Sayfa 1–1000000, adet 1–100 aralığında olmalıdır.") : (sayfa - 1) * adet;

    [HttpGet("depremler/{id:guid}")]
    public async Task<ActionResult<Kayit<Olay>>> Oku(Guid id, CancellationToken ct) =>
        await db.Depremler.FindAsync([id], ct) is { } d ? d.Oku() : NotFound();

    [HttpPost("depremler"), Yonetim, ProducesResponseType<Islem>(201)]
    public async Task<ActionResult<Islem>> Ekle(Olay o, CancellationToken ct)
    {
        var sonuc = await olayKayit.YazAsync(null, o, ct);
        return CreatedAtAction(nameof(Oku), new { id = sonuc.DepremId }, sonuc);
    }

    [HttpPut("depremler/{id:guid}"), Yonetim]
    public async Task<ActionResult<Islem>> Guncelle(Guid id, Olay o, CancellationToken ct)
    {
        if (!await db.Depremler.AnyAsync(x => x.Id == id, ct)) return NotFound();
        return await olayKayit.YazAsync(id, o, ct);
    }

    [HttpGet("hesaplamalar/{id:guid}")]
    public async Task<ActionResult<Kayit<Hesap>>> HesapOku(Guid id, CancellationToken ct) =>
        await db.Hesaplar.FindAsync([id], ct) is { } h ? h.Oku() : NotFound();

    [HttpGet("depremler/{id:guid}/hesaplamalar")]
    public async Task<ActionResult<IEnumerable<Kayit<Hesap>>>> Gecmis(Guid id, CancellationToken ct, int sayfa = 1, int adet = 25)
    {
        if (!await db.Depremler.AnyAsync(x => x.Id == id, ct)) return NotFound();
        return (await db.Hesaplar.Where(x => x.DepremId == id).OrderByDescending(x => x.Zaman).ThenBy(x => x.Id)
            .Skip(Atla(sayfa, adet)).Take(adet).ToListAsync(ct)).Select(x => x.Oku()).ToList();
    }

    [HttpGet("uyarilar")]
    public async Task<IEnumerable<Kayit<Uyari>>> Uyarilar(CancellationToken ct, int sayfa = 1, int adet = 25, bool? onaylandi = null)
    {
        var q = db.Uyarilar.AsNoTracking();
        if (onaylandi.HasValue) q = q.Where(x => (x.OnayZamani != null) == onaylandi.Value);
        return (await q.OrderByDescending(x => x.Zaman).ThenBy(x => x.Id).Skip(Atla(sayfa, adet)).Take(adet).ToListAsync(ct)).Select(x => x.Oku());
    }

    [HttpGet("uyarilar/{id:guid}")]
    public async Task<ActionResult<Kayit<Uyari>>> UyariOku(Guid id, CancellationToken ct) =>
        await db.Uyarilar.FindAsync([id], ct) is { } u ? u.Oku() : NotFound();

    [HttpPost("uyarilar/{id:guid}/onay"), Yonetim]
    public async Task<ActionResult<Kayit<Uyari>>> Onay(Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var t = DateTimeOffset.UtcNow;
        if (await db.Uyarilar.Where(x => x.Id == id && x.OnayZamani == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.OnayZamani, t), ct) > 0)
        {
            db.Kaydet(id, "Proje uyarısı onaylandı");
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return await UyariOku(id, ct);
    }
}
