using Jenga.DataAccess.Data;
using Jenga.DataAccess.Services.IKYS;
using Jenga.Utility.Logging;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Jenga.BlazorUI.Tests;

public sealed class PersonelDashboardIdentityTests
{
    [Fact]
    public async Task MissingIdentityFieldsOnAnotherEmployeePreserveExistingDemographics()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var factory = new Database(connection);
        await using var db = factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE Kimlik_Table (
                Id INTEGER PRIMARY KEY, PersonelId INTEGER, TCKimlikNo INTEGER,
                BabaAdi TEXT, AnneAdi TEXT, DogumYeri TEXT, DogumTar TEXT,
                MedeniHali TEXT, EvlilikTar TEXT, Cinsiyet TEXT, EskiSoyadi TEXT,
                KanGrubu TEXT, DogumGunuKutlama INTEGER, EvlilikKutlama INTEGER,
                Aciklama TEXT, Olusturan TEXT, OlusturmaTarihi TEXT, Degistiren TEXT, DegistirmeTarihi TEXT
            );
            INSERT INTO Kimlik_Table (PersonelId, Cinsiyet, DogumTar)
            VALUES (1, 'Kadın', '1984-06-15'), (2, NULL, NULL);
            """);

        var result = await new KimlikService(factory, NullLogService.Instance).GetAllAsync();

        Assert.True(result.IsSuccess, result.Error.ToString());
        Assert.Equal(2, result.Value.Count);
        var employee = Assert.Single(result.Value, k => k.PersonelId == 1);
        Assert.Equal("Kadın", employee.Cinsiyet);
        Assert.Equal(new DateTime(1984, 6, 15), employee.DogumTar);
    }

    private sealed class Database(SqliteConnection connection) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
    }
}
