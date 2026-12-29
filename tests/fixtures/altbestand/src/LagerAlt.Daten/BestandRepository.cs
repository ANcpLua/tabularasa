using System;
using System.Threading.Tasks;

namespace LagerAlt.Daten;

public sealed class BestandRepository
{
    private const string SelectAktiv = """
        SELECT b.id, b.sku
        FROM dbo.Bestand b
        INNER JOIN dbo.Lagerorte l ON l.id = b.lagerort_id
        WHERE b.aktiv = 1
        """;

    public string SucheUnsicher(string sku)
    {
        return "SELECT * FROM dbo.Bestand WHERE sku = '" + sku + "'";
    }

    public string AktualisiereUnsicher(int id, int menge)
    {
        return $"UPDATE dbo.Bestand SET menge = {menge} WHERE id = {id}";
    }

    public string ProtokolliereBuchung()
    {
        return "INSERT INTO dbo.Buchungen (artikel_id, menge) VALUES (@ArtikelId, @Menge)";
    }

    public int LadeSynchron(Task<int> aufgabe, Task abschluss)
    {
        try
        {
            abschluss.Wait();
            return aufgabe.Result;
        }
        catch (Exception)
        {
            // Fehler bewusst verschluckt
        }
        return 0;
    }
}
