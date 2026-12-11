namespace Jenga.Models.TBYS;

public sealed record TasinmazListeSatiri(
    int Id, string? EmlakSicilNo, string? SorumluBolge, string? Bagisci, string? Adres,
    string? Mahalle, string? Il, string? Ilce, string? MulkiyetSekli, string? Cinsi,
    string? KullanimSekli, string? BagisYili, DateTime? BagisTarihi,
    string? AdaNo, string? ParselNo, string? KiraDurumu)
{
    public string? ListeAdresi => Adres ?? Mahalle;
    public string IlIlce => $"{Il ?? "—"} / {Ilce ?? "—"}";
    public int? SayisalBagisYili => int.TryParse(BagisYili, out var yil) ? yil : null;
}
