using System.Net;
using System.Reflection;
using Jenga.BlazorUI.Components.Common;
using Jenga.BlazorUI.Components.Pages.TBYS;
using Jenga.BlazorUI.Services.Common;
using Jenga.Models.TBYS;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jenga.BlazorUI.Tests;

public sealed class TasinmazBagisDashboardTests
{
    [Fact]
    public void OtomatikGuncellemeKapaliyken_YenidenCizimGrafikSerisiniKorur()
    {
        var grafik = new GenericChart<int>();
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(grafik.AutoUpdate)] = false,
            [nameof(grafik.Items)] = new[] { 2025, 2026 },
            [nameof(grafik.LabelSelector)] = (Func<int, string>)(yil => yil.ToString()),
            [nameof(grafik.ValueSelector)] = (Func<int, decimal?>)(_ => 1)
        }).SetParameterProperties(grafik);

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = grafik.GetType();
        var parametreleriUygula = type.GetMethod("OnParametersSet", flags)!.CreateDelegate<Action>(grafik);
        var chart = type.GetField("_chart", flags)!;
        var options = type.GetField("_options", flags)!;
        parametreleriUygula();
        chart.SetValue(grafik, Activator.CreateInstance(chart.FieldType));
        var ilkAyarlar = options.GetValue(grafik)!;
        var seri = ilkAyarlar.GetType().GetProperty("Series")!;
        var ilkSeri = Activator.CreateInstance(seri.PropertyType);
        seri.SetValue(ilkAyarlar, ilkSeri);

        parametreleriUygula();
        Assert.Same(ilkSeri, seri.GetValue(options.GetValue(grafik)));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(10)]
    public async Task YilDetayi_SecilenYilinTasinmazlariniVeDegerleriniBirKezGosterir(int donem)
    {
        using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IModalService, ModalService>().BuildServiceProvider();
        await using var renderer = new KontrolListeTests.TestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        using var dashboard = new TasinmazBagisDashboard();
        var type = dashboard.GetType();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        type.GetProperty("ModalService", flags)!.SetValue(dashboard, services.GetRequiredService<IModalService>());
        var yil = DateTime.Today.Year - 1;
        var bagislar = (List<Bagis>)type.GetField("_bagislar", flags)!.GetValue(dashboard)!;
        bagislar.AddRange([
            new() { BagisYili = yil, TasinmazId = 1 },
            new() { BagisYili = yil, TasinmazId = 1 },
            new() { BagisYili = yil, TasinmazId = 2 },
            new() { BagisYili = yil, TasinmazId = 99 },
            new() { BagisYili = yil + 1, TasinmazId = 3 }
        ]);
        var tasinmazlar = (Dictionary<int, Tasinmaz>)type.GetField("_tasinmazlarById", flags)!.GetValue(dashboard)!;
        tasinmazlar[1] = new() { Id = 1, EmlakSicilNo = "S-01", EmlakBeyanDegeri = 1000, TahminiRayicDegeri = 2000, YaklasikPiyasaDegeri = 5000 };
        tasinmazlar[2] = new() { Id = 2, EmlakSicilNo = "S-02", EmlakBeyanDegeri = 300, TahminiRayicDegeri = 400, YaklasikPiyasaDegeri = 0 };
        tasinmazlar[3] = new() { Id = 3, EmlakSicilNo = "S-03" };

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var modal = renderer.BeginRenderingComponent(typeof(ModalComponent), ParameterView.Empty);
            await modal.QuiescenceTask;
            type.GetMethod("YilSayisiSec", flags)!.Invoke(dashboard, [donem]);
            var ac = type.GetMethod("YilDetayiniAcAsync", flags)!.CreateDelegate<Func<int, Task>>(dashboard);
            await ac(-1);
            await ac(donem);
            Assert.DoesNotContain("role=\"dialog\"", modal.ToHtmlString());

            await ac(donem - 2);
            var html = WebUtility.HtmlDecode(modal.ToHtmlString());
            Assert.Contains($"{yil} Yılı Taşınmaz Bağışları", html);
            Assert.Contains("4 bağış kaydı", html);
            Assert.Contains("2 farklı taşınmaz", html);
            Assert.Contains("1 bağış kaydı bir taşınmazla eşleştirilemedi", html);
            Assert.Contains("S-01", html);
            Assert.Contains("S-02", html);
            Assert.DoesNotContain("S-03", html);
            Assert.Contains("1.300 ₺", html);
            Assert.Contains("2.400 ₺", html);
            Assert.Contains("5.000 ₺", html);
            Assert.Contains("Belirlenmedi", html);

            foreach (var index in new[] { donem - 2, donem - 1, donem - 2 })
            {
                var kapat = renderer.DugmeBul(0, "Kapat");
                Assert.NotNull(kapat);
                await renderer.DispatchEventAsync(kapat.Value, null, new MouseEventArgs());
                Assert.DoesNotContain("role=\"dialog\"", modal.ToHtmlString());

                await ac(index);
                var detay = WebUtility.HtmlDecode(modal.ToHtmlString());
                Assert.Contains(index == donem - 1 ? "S-03" : "S-01", detay);
                Assert.DoesNotContain(index == donem - 1 ? "S-01" : "S-03", detay);
            }
        });
    }
}
