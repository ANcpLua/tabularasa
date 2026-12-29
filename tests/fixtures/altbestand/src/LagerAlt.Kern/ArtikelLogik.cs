using System;

namespace LagerAlt.Kern;

// SELECT * FROM KommentarTabelle WHERE id = 1
/*
 * async void IgnorierterKommentar() { Thread.Sleep(100); }
 * catch (Exception) { }
 */
public sealed class ArtikelLogik
{
    public string PruefeStueckzahl(int stueckzahl, bool gesperrt, string? hinweis)
    {
        var text = "Kein Treffer: DateTime.Now, Thread.Sleep(1), task.Result, catch {}";
        if (gesperrt || stueckzahl < 0)
        {
            return "Gesperrt oder ungültige Stückzahl";
        }
        if (stueckzahl == 0 && hinweis is null)
        {
            var zeitpunkt = DateTime.Now;
            return zeitpunkt.Year > 2020 ? "Nachbestellung nötig" : text;
        }
        return hinweis ?? "Bestand in Ordnung (Prüfung abgeschlossen)";
    }
}
