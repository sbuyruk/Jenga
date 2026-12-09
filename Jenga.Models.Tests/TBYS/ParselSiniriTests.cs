using System.Text;
using System.Text.Json;
using Jenga.Models.TBYS;
using Xunit;

namespace Jenga.Models.Tests.TBYS;

public class ParselSiniriTests
{
    private static string Halka(string sinir, string koordinatlar) =>
        $"<{sinir}><LinearRing><coordinates>{koordinatlar}</coordinates></LinearRing></{sinir}>";

    private static async Task<ParselSiniri> OkuAsync(string icerik)
    {
        var kml = $"""<kml xmlns="http://www.opengis.net/kml/2.2"><Placemark><MultiGeometry>{icerik}</MultiGeometry></Placemark></kml>""";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(kml));
        return await ParselSiniri.KmlOkuAsync(stream);
    }

    [Fact]
    public async Task CokParcaliSinir_IcHalkayiVeKoordinatSirasiniKorur()
    {
        var dis = Halka("outerBoundaryIs", "32,39,0 33,39,0 33,40,0 32,40,0");
        var ic = Halka("innerBoundaryIs", "32.2,39.2 32.2,39.4 32.4,39.4");
        var ikinci = Halka("outerBoundaryIs", "34,40 35,40 35,41");
        var sonuc = await OkuAsync($"<Polygon>{dis}{ic}</Polygon><Polygon>{ikinci}</Polygon>");
        using var belge = JsonDocument.Parse(sonuc.GeoJson);
        Assert.Equal("MultiPolygon", belge.RootElement.GetProperty("type").GetString());
        var parcalar = belge.RootElement.GetProperty("coordinates");
        Assert.Equal(2, parcalar.GetArrayLength());
        Assert.Equal(2, parcalar[0].GetArrayLength());
        Assert.Equal("[32,39]", parcalar[0][0][0].GetRawText());
        Assert.Equal("[32,39]", parcalar[0][0][4].GetRawText());
        Assert.Equal("[32.2,39.2]", parcalar[0][1][3].GetRawText());
    }

    [Theory]
    [InlineData("<Point><coordinates>32,39</coordinates></Point>")]
    [InlineData("<Polygon/>")]
    [InlineData("<Polygon><outerBoundaryIs><LinearRing><coordinates>32,91 33,39 33,40</coordinates></LinearRing></outerBoundaryIs></Polygon>")]
    [InlineData("<Polygon><outerBoundaryIs><LinearRing><coordinates>32,39 33,40 34,41</coordinates></LinearRing></outerBoundaryIs></Polygon>")]
    public async Task GecersizSiniriReddeder(string icerik) =>
        await Assert.ThrowsAsync<InvalidDataException>(() => OkuAsync(icerik));
}
