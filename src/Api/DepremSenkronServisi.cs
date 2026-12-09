using Deprem.Application;
using Deprem.Infrastructure;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Harici katalogları periyodik olarak içeri alır. Sağlayıcı hataları birbirinden bağımsız ele alınır.
/// </summary>
public sealed class DepremSenkronServisi(
    IServiceScopeFactory scopeFactory,
    ILogger<DepremSenkronServisi> logger) : BackgroundService
{
    private readonly Dictionary<string, DateTimeOffset> _sonBasariliSenkron = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await Senkronize(stoppingToken);
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Uygulama normal şekilde kapanıyor.
        }
    }

    private async Task Senkronize(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var servisler = scope.ServiceProvider.GetServices<IOlaySaglayici>();
        var kayit = scope.ServiceProvider.GetRequiredService<OlayKayitServisi>();
        var db = scope.ServiceProvider.GetRequiredService<Veritabani>();

        try
        {
            if (!await db.Database.CanConnectAsync(ct))
            {
                logger.LogWarning("Deprem sağlayıcı senkronizasyonu atlandı: veritabanına erişilemiyor.");
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Deprem sağlayıcı senkronizasyonu için veritabanı kontrolü başarısız.");
            return;
        }

        foreach (var saglayici in servisler)
        {
            ct.ThrowIfCancellationRequested();
            var baslangic = _sonBasariliSenkron.TryGetValue(saglayici.Ad, out var onceki)
                ? onceki.AddMinutes(-5)
                : DateTimeOffset.UtcNow.AddDays(-30);

            var okunan = 0;
            var eklenenVeyaGuncellenen = 0;
            try
            {
                await foreach (var olay in saglayici.Oku(baslangic, ct).WithCancellation(ct))
                {
                    okunan++;
                    try
                    {
                        if (await kayit.KaydetSaglayiciAsync(olay, ct)) eklenenVeyaGuncellenen++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        db.ChangeTracker.Clear();
                        logger.LogWarning(ex, "{Saglayici} olay kaydı işlenemedi. Kaynak kimliği: {KaynakKimligi}",
                            saglayici.Ad, olay.KaynakKimligi);
                    }
                }

                _sonBasariliSenkron[saglayici.Ad] = DateTimeOffset.UtcNow;
                logger.LogInformation(
                    "{Saglayici} senkronizasyonu tamamlandı. Okunan: {Okunan}, yeni veya güncellenen: {Degisen}.",
                    saglayici.Ad, okunan, eklenenVeyaGuncellenen);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{Saglayici} deprem kataloğundan veri alınamadı; sonraki turda yeniden denenecek.", saglayici.Ad);
            }
        }
    }
}
