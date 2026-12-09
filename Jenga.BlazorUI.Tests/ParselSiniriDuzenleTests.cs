using System.Reflection;
using System.Text;
using Jenga.BlazorUI.Components.TBYS;
using Jenga.DataAccess.Services.TBYS;
using Jenga.Models.TBYS;
using Jenga.Utility.Results;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Xunit;

namespace Jenga.BlazorUI.Tests;

public class ParselSiniriDuzenleTests
{
    [Fact]
    public async Task KayitYalnizcaSonSecilenDosyaninHaritasiAcildigindaYapilir()
    {
        const string mevcut = """{"type":"Polygon","coordinates":[[[30,39],[31,39],[31,40],[30,39]]]}""";
        const string kml = """<kml xmlns="http://www.opengis.net/kml/2.2"><Polygon><outerBoundaryIs><LinearRing><coordinates>32,39 33,39 33,40</coordinates></LinearRing></outerBoundaryIs></Polygon></kml>""";
        var kayitlar = new List<object?[]>();
        var servis = KontrolListeTests.Fake<ITasinmazKontrolService>.Olustur((ad, args) =>
        {
            if (ad == nameof(ITasinmazKontrolService.GetDuzenlenecekParselAsync)) return Task.FromResult(Result.Success<string?>(mevcut));
            Assert.Equal(nameof(ITasinmazKontrolService.ParselSiniriniGuncelleAsync), ad);
            kayitlar.Add(args!);
            return Task.FromResult(Result.Success());
        });
        var js = new OnizlemeJS();
        var bilesenler = new Bilesenler();
        using var services = new ServiceCollection().AddLogging().AddSingleton(servis)
            .AddSingleton<IComponentActivator>(bilesenler).AddSingleton<IJSRuntime>(js).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<ParselSiniriDuzenle>(ParameterView.FromDictionary(
                new Dictionary<string, object?> { [nameof(ParselSiniriDuzenle.TasinmazId)] = 17 }));
            var form = bilesenler.Form!;
            Task Tikla(string ad, params object[] args) => ((IHandleEvent)form).HandleEventAsync(
                new EventCallbackWorkItem((Func<Task>)(() => (Task)typeof(ParselSiniriDuzenle)
                    .GetMethod(ad, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(form, args)!)), null);
            Task DosyaSec(string icerik) => Tikla("DosyaSecAsync", new InputFileChangeEventArgs([new Dosya(icerik)]));

            await Tikla("AcAsync");
            await DosyaSec(kml);
            await Tikla("KaydetAsync");
            Assert.Empty(kayitlar);
            await ((IHandleAfterRender)bilesenler.Harita!).OnAfterRenderAsync();
            Assert.Equal(mevcut, js.Sinirlar![1]);
            await DosyaSec("geçersiz dosya");
            await Tikla("KaydetAsync");
            Assert.Empty(kayitlar);
            await DosyaSec(kml);
            await ((IHandleAfterRender)bilesenler.Harita!).OnAfterRenderAsync();
            await Tikla("KaydetAsync");
            var kayit = Assert.Single(kayitlar);
            Assert.Equal(17, kayit[0]);
            Assert.Equal(mevcut, kayit[1]);
            Assert.Equal(js.Sinirlar[2], Assert.IsType<ParselSiniri>(kayit[2]).GeoJson);
            Assert.Contains("Parsel sınırı kaydedildi.", System.Net.WebUtility.HtmlDecode(root.ToHtmlString()));
        });
    }

    private sealed class Dosya(string icerik) : IBrowserFile
    {
        public string Name => "ornek.kml";
        public long Size => Encoding.UTF8.GetByteCount(icerik);
        public DateTimeOffset LastModified => default;
        public string ContentType => "application/vnd.google-earth.kml+xml";
        public Stream OpenReadStream(long maxAllowedSize, CancellationToken cancellationToken) => new MemoryStream(Encoding.UTF8.GetBytes(icerik));
    }

    private sealed class Bilesenler : IComponentActivator
    {
        public ParselSiniriDuzenle? Form;
        public ParselSiniriOnizleme? Harita;
        public IComponent CreateInstance(Type type)
        {
            var instance = (IComponent)Activator.CreateInstance(type)!;
            if (instance is ParselSiniriDuzenle form) Form = form;
            if (instance is ParselSiniriOnizleme harita) Harita = harita;
            return instance;
        }
    }

    private sealed class OnizlemeJS : IJSRuntime, IJSObjectReference
    {
        public object?[]? Sinirlar;
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        {
            if (identifier == "olustur") Sinirlar = args;
            return ValueTask.FromResult(identifier is "olustur" or "import" ? (T)(object)this : default!);
        }
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken ct, object?[]? args) => InvokeAsync<T>(identifier, args);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
