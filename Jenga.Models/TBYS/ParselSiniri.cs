using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Jenga.Models.TBYS;

public sealed class ParselSiniri
{
    public const int AzamiDosyaBoyutu = 5 * 1024 * 1024;
    private static readonly XNamespace Kml = "http://www.opengis.net/kml/2.2";
    public string GeoJson { get; }

    private ParselSiniri(string geoJson) => GeoJson = geoJson;

    public static async Task<ParselSiniri> KmlOkuAsync(Stream dosya, CancellationToken ct = default)
    {
        using var reader = XmlReader.Create(dosya, new XmlReaderSettings
        {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
            MaxCharactersInDocument = AzamiDosyaBoyutu
        });
        var belge = await XDocument.LoadAsync(reader, LoadOptions.None, ct);
        if (belge.Root?.Name != Kml + "kml") throw new InvalidDataException("KML 2.2 biçiminde bir dosya seçin.");

        var poligonlar = new List<List<List<double[]>>>();
        foreach (var poligon in belge.Descendants(Kml + "Polygon"))
        {
            ct.ThrowIfCancellationRequested();
            var halkalar = new List<List<double[]>> { HalkaOku(poligon.Element(Kml + "outerBoundaryIs"), true) };
            foreach (var ic in poligon.Elements(Kml + "innerBoundaryIs")) halkalar.Add(HalkaOku(ic, false));
            poligonlar.Add(halkalar);
        }

        return poligonlar.Count switch
        {
            0 => throw new InvalidDataException("Dosyada parsel sınırı içeren bir poligon bulunamadı."),
            1 => new(JsonSerializer.Serialize(new { type = "Polygon", coordinates = poligonlar[0] })),
            _ => new(JsonSerializer.Serialize(new { type = "MultiPolygon", coordinates = poligonlar }))
        };
    }

    private static List<double[]> HalkaOku(XElement? sinir, bool disHalka)
    {
        var koordinatlar = sinir?.Element(Kml + "LinearRing")?.Element(Kml + "coordinates")?.Value;
        if (string.IsNullOrWhiteSpace(koordinatlar)) throw new InvalidDataException("Sınır halkasının koordinatları eksik.");
        var noktalar = new List<double[]>();
        foreach (var konum in koordinatlar.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var parcalar = konum.Split(',');
            if (parcalar.Length is < 2 or > 3 ||
                !double.TryParse(parcalar[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var boylam) ||
                !double.TryParse(parcalar[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var enlem) ||
                !double.IsFinite(boylam) || !double.IsFinite(enlem) || Math.Abs(boylam) > 180 || Math.Abs(enlem) > 90)
                throw new InvalidDataException("Poligonda geçersiz boylam veya enlem var.");
            noktalar.Add([boylam, enlem]);
        }
        var ilk = noktalar[0];
        if (!ilk.SequenceEqual(noktalar[^1])) noktalar.Add(ilk);
        double alan = 0;
        for (int i = 1; i < noktalar.Count - 1; i++)
        {
            var a = noktalar[i];
            var b = noktalar[i + 1];
            alan += (a[0] - ilk[0]) * (b[1] - ilk[1]) - (b[0] - ilk[0]) * (a[1] - ilk[1]);
        }
        if (alan == 0) throw new InvalidDataException("Poligon halkası alan oluşturmuyor.");
        if ((alan > 0) != disHalka) noktalar.Reverse();
        return noktalar;
    }
}
