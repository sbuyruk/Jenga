using System.Net;
using System.Reflection;
using Jenga.BlazorUI.Components.Common;
using Jenga.BlazorUI.Components.TBYS;
using Jenga.DataAccess.Services.TBYS;
using Jenga.Models.TBYS;
using Jenga.Utility.Results;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Xunit;

namespace Jenga.BlazorUI.Tests;

public class TasinmazListeDonusTests
{
    [Theory]
    [InlineData("/tbys/tasinmaz-harita", false)]
    [InlineData("/tbys/tasinmaz-harita?tasinmazId=20", true)]
    public async Task HaritadanDonusteFiltreAramaVeSayfaGuncelKayitlaraUygulanir(string hedef, bool kayitlarAzaldi)
    {
        var satirlar = Enumerable.Range(1, 60).Select(id => new TasinmazListeSatiri(
            id, null, null, null, id % 2 == 0 ? "Örnek adres" : "Başka adres", null,
            id <= 50 ? "İzmir" : "Ankara", null, null, null, null, null, null, null, null,
            id <= 40 ? "Kirada" : "Boş")).ToList();
        var servis = KontrolListeTests.Fake<ITbysSearchService>.Olustur((_, _) =>
            Task.FromResult(Result.Success(satirlar.ToList())));
        var nav = new ListeNavigation();
        var bilesenler = new Bilesenler();
        using var provider = TestServisleri(servis, bilesenler, nav);
        var log = provider.GetRequiredService<ILoggerFactory>();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        await using (var liste = new HtmlRenderer(provider, log))
        {
            await liste.Dispatcher.InvokeAsync(async () =>
            {
                await liste.RenderComponentAsync<TasinmazListeTablosu>();
                await ((IHandleAfterRender)bilesenler.Liste).OnAfterRenderAsync();
                await ((IHandleAfterRender)bilesenler.Kilit).OnAfterRenderAsync();
                var form = bilesenler.Liste;
                typeof(TasinmazListeTablosu).GetField("_il", flags)!.SetValue(form, "İzmir");
                typeof(TasinmazListeTablosu).GetField("_kira", flags)!.SetValue(form, "Kirada");
                await ((IHandleEvent)form).HandleEventAsync(new EventCallbackWorkItem(
                    (Action)(() => typeof(TasinmazListeTablosu).GetMethod("Filtrele", flags)!.Invoke(form, null))), null);
                var tablo = bilesenler.Tablo;
                tablo.GetType().GetProperty("BoundPageSize", flags)!.SetValue(tablo, 5);
                tablo.GetType().GetProperty("SearchText", flags)!.SetValue(tablo, "Örnek");
                tablo.SortBy(nameof(TasinmazListeSatiri.Id));
                tablo.SortBy(nameof(TasinmazListeSatiri.Id));
                tablo.GetType().GetMethod("NextPage", flags)!.Invoke(tablo, null);
                tablo.GetType().GetMethod("NextPage", flags)!.Invoke(tablo, null);
                Assert.Equal(20, tablo.CurrentPageItems[0].Id);
                Assert.True(await nav.AyrilAsync(hedef));
            });
        }
        if (kayitlarAzaldi) satirlar.RemoveAll(r => r.Id > 14);
        await using var donus = new HtmlRenderer(provider, log);
        await donus.Dispatcher.InvokeAsync(async () =>
        {
            var root = await donus.RenderComponentAsync<TasinmazListeTablosu>();
            await ((IHandleAfterRender)bilesenler.Liste).OnAfterRenderAsync();
            Assert.Equal(new GenericTableViewState("Örnek", kayitlarAzaldi ? 2 : 3, 5, nameof(TasinmazListeSatiri.Id), true), bilesenler.Tablo.CurrentView);
            Assert.Equal(kayitlarAzaldi ? 4 : 20, bilesenler.Tablo.CurrentPageItems[0].Id);
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("aria-sort=\"descending\"", html);
            Assert.Matches("<select[^>]*id=\"tasinmaz-il\"[^>]*value=\"İzmir\"", html);
            Assert.Matches("<select[^>]*id=\"tasinmaz-kira\"[^>]*value=\"Kirada\"", html);
        });
    }

    [Fact]
    public async Task DokuzBaslikTiklandigindaGorunenDegerlerIkiYondeSiralanir()
    {
        var a = new TasinmazListeSatiri(10, null, "Batı", "Cem", null, "Ada", "Ankara", "Polatlı",
            "Tam", "Arsa", null, "2001", new DateTime(2020, 12, 1), null, null, null);
        var b = a with { Id = 2, SorumluBolge = "Merkez", Bagisci = "Ali", Adres = "Çam", Ilce = "Bala",
            MulkiyetSekli = "Hisseli", Cinsi = "Tarla", BagisYili = "999", BagisTarihi = new DateTime(2020, 1, 31) };
        var servis = KontrolListeTests.Fake<ITbysSearchService>.Olustur((_, _) =>
            Task.FromResult(Result.Success(new List<TasinmazListeSatiri> { a, b })));
        var bilesenler = new Bilesenler();
        using var provider = TestServisleri(servis, bilesenler, new ListeNavigation());
        await using var renderer = new KontrolListeTests.TestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(TasinmazListeTablosu), ParameterView.Empty);
            await root.QuiescenceTask;
            await ((IHandleAfterRender)bilesenler.Liste).OnAfterRenderAsync();
            (string Baslik, int IlkId)[] sutunlar = [("Taşınmaz No", 2), ("Sorumlu Bölge", 10), ("Bağışçı", 2),
                ("Adres", 10), ("İl / İlçe", 2), ("M. Şekli", 2), ("Cinsi", 10), ("Bağış Yılı", 2), ("Bağış Tarihi", 2)];
            foreach (var (baslik, ilkId) in sutunlar)
            {
                Task Tikla() => renderer.DispatchEventAsync(
                    renderer.DugmeBul(0, $"{baslik} ile sırala")!.Value, null, new MouseEventArgs());
                await Tikla();
                Assert.Equal(ilkId, bilesenler.Tablo.CurrentPageItems[0].Id);
                Assert.Contains("aria-sort=\"ascending\"", root.ToHtmlString());
                await Tikla();
                Assert.Equal(ilkId, bilesenler.Tablo.CurrentPageItems[1].Id);
                Assert.Contains("aria-sort=\"descending\"", root.ToHtmlString());
            }
        });
    }

    private static ServiceProvider TestServisleri(ITbysSearchService servis, Bilesenler bilesenler, NavigationManager nav) =>
        new ServiceCollection().AddLogging().AddSingleton(servis)
            .AddSingleton<IJSRuntime, OturumDeposu>().AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .AddSingleton<ProtectedSessionStorage>().AddSingleton<IComponentActivator>(bilesenler)
            .AddSingleton(nav).BuildServiceProvider();

    private sealed class ListeNavigation : NavigationManager
    {
        public ListeNavigation() => Initialize("http://localhost/", "http://localhost/tbys/tasinmaz-listesi");
        protected override void SetNavigationLockState(bool value) { }
        public ValueTask<bool> AyrilAsync(string hedef) => NotifyLocationChangingAsync(ToAbsoluteUri(hedef).AbsoluteUri, null, true);
    }

    private sealed class Bilesenler : IComponentActivator
    {
        public TasinmazListeTablosu Liste = null!;
        public GenericTable<TasinmazListeSatiri> Tablo = null!;
        public NavigationLock Kilit = null!;
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is TasinmazListeTablosu liste) Liste = liste;
            if (component is GenericTable<TasinmazListeSatiri> tablo) Tablo = tablo;
            if (component is NavigationLock kilit) Kilit = kilit;
            return component;
        }
    }

    private sealed class OturumDeposu : IJSRuntime
    {
        private readonly Dictionary<string, string> _kayitlar = [];
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, default, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken ct, object?[]? args)
        {
            var key = (string)args![0]!;
            switch (identifier)
            {
                case "sessionStorage.setItem": _kayitlar[key] = (string)args[1]!; break;
                case "sessionStorage.removeItem": _kayitlar.Remove(key); break;
                case "sessionStorage.getItem": return ValueTask.FromResult((T)(object?)_kayitlar.GetValueOrDefault(key)!);
            }
            return ValueTask.FromResult(default(T)!);
        }
    }
}
