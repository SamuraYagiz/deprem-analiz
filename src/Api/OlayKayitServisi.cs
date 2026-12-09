using System.Data;
using System.Text.Json;
using Deprem.Application;
using Deprem.Domain;
using Deprem.Infrastructure;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Tüm deprem olaylarını aynı doğrulama, hesaplama, uyarı ve işlem izi akışından geçirir.
/// Manuel kayıtlar ve harici katalog sağlayıcıları aynı servisi kullanır.
/// </summary>
public sealed class OlayKayitServisi(Veritabani db, Katalog katalog, OlayKontrol kontrol)
{
    public async Task<Islem> YazAsync(Guid? id, Olay o, CancellationToken ct)
    {
        await kontrol.ValidateAndThrowAsync(o, ct);
        var sonuc = katalog.Hesapla(o.Model);

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var zaman = DateTimeOffset.UtcNow;
        var d = id.HasValue
            ? await db.Depremler.SingleAsync(x => x.Id == id.Value, ct)
            : new DepremSatiri { Id = Guid.NewGuid(), Zaman = zaman };
        d.Ata(o);
        if (!id.HasValue) db.Depremler.Add(d);

        var h = new HesapSatiri
        {
            Id = Guid.NewGuid(),
            DepremId = d.Id,
            Zaman = zaman,
            SonucJson = JsonSerializer.Serialize(sonuc)
        };
        db.Hesaplar.Add(h);

        Guid? uyariId = null;
        var bolge = katalog.Bul(sonuc.Bolge);
        if (Model.UyariGerekir(sonuc, bolge))
        {
            var kural = $"{sonuc.Bolge}/{sonuc.Surum}/eşik-{bolge.UyariEsigi}/seviye-{sonuc.Sinif.Seviye}";
            uyariId = await db.Uyarilar
                .Where(x => x.DepremId == d.Id && x.Kural == kural)
                .Select(x => (Guid?)x.Id)
                .SingleOrDefaultAsync(ct);

            if (uyariId == null)
            {
                var u = new UyariSatiri
                {
                    Id = Guid.NewGuid(),
                    DepremId = d.Id,
                    HesapId = h.Id,
                    Kural = kural,
                    Seviye = sonuc.Sinif.Seviye,
                    Zaman = zaman
                };
                db.Uyarilar.Add(u);
                uyariId = u.Id;
                db.Kaydet(u.Id, "Proje uyarısı oluştu");
            }
        }

        db.Kaydet(h.Id, id.HasValue ? "Olay güncellendi ve yeniden hesaplandı" : "Olay alındı ve hesaplandı");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(d.Id, h.Id, uyariId, sonuc);
    }

    /// <summary>
    /// Sağlayıcı kimliği aynı olan kaydı ikinci kez eklemez. Sağlayıcı bir olayı güncellediyse
    /// aynı olay kaydını günceller ve yeni bir hesap geçmişi üretir.
    /// </summary>
    public async Task<bool> KaydetSaglayiciAsync(Olay o, CancellationToken ct)
    {
        var mevcut = await db.Depremler.SingleOrDefaultAsync(
            x => x.Saglayici == o.Saglayici && x.KaynakKimligi == o.KaynakKimligi, ct);

        if (mevcut is null)
        {
            await YazAsync(null, o, ct);
            return true;
        }

        var onceki = mevcut.Oku().Veri;
        if (AyniOlay(onceki, o)) return false;

        await YazAsync(mevcut.Id, o, ct);
        return true;
    }

    private static bool AyniOlay(Olay a, Olay b) =>
        a.Model.Buyukluk == b.Model.Buyukluk &&
        a.Model.DerinlikKm == b.Model.DerinlikKm &&
        a.Model.Bolge == b.Model.Bolge &&
        a.BuyuklukTuru == b.BuyuklukTuru &&
        a.Enlem == b.Enlem &&
        a.Boylam == b.Boylam &&
        a.Yer == b.Yer &&
        a.OlusZamani.ToUniversalTime() == b.OlusZamani.ToUniversalTime();
}
