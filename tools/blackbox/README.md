# Black-Box-Prüfungen für die API (`tools/blackbox`)

Prüft die C#-API rein von außen über HTTP — ohne C#-Kenntnisse, ohne `pip install`, nur mit Python 3.11+
(Standardbibliothek + `unittest`). Läuft unter Windows 11 ohne Adminrechte (bindet nur an `127.0.0.1`).
Ändert sich innen im C#-Code die Umsetzung, bleiben diese Tests trotzdem gültig.

## 1. Alles mit einem Befehl prüfen

Im Hauptordner des Repositories:

```powershell
python -m tools.blackbox
```

Was dabei passiert:
1. Baut `src/Tabularasa.Api` (mit `--no-build` überspringbar, wenn schon gebaut).
2. Startet die API auf einem freien Port (`127.0.0.1`) mit einer leeren temporären SQLite-Datei (`SeedAtStart=false`).
3. Wartet auf `GET /health` (`200 OK`).
4. Führt alle `unittest`-Prüfungen aus (OpenAPI-Prüfer, Diff-Werkzeug und die `WorkItems`-HTTP-Tests).
5. Beendet die API (inkl. Kindprozess unter Windows) und löscht die temporäre SQLite-Datei — auch bei Fehlern oder `Strg+C`.

Nützliche Schalter:
- `python -m tools.blackbox -v` — zeigt jeden einzelnen Testnamen.
- `python -m tools.blackbox --show-notes` — zeigt Hinweise zu Feldern, die im OpenAPI-Dokument nicht stehen (z. B. `traceId` oder `code` in `ProblemDetails`).
- `python -m tools.blackbox --url http://127.0.0.1:5080` — prüft eine bereits laufende API, ohne selbst `dotnet` zu starten.
- `python -m unittest discover -s tools/blackbox` — startet `unittest` direkt (startet bei Bedarf die API selbst).

## 2. Alte und neue API vergleichen (nur GET)

Um Antworten einer alten und einer neuen API-Adresse nebeneinander zu prüfen, genügt eine Textdatei mit Pfaden
(eine Anfrage pro Zeile, `#` ist Kommentar) oder eine JSON-Liste:

```text
# anfragen.txt
/api/work-items?page=1&pageSize=20
/api/work-items?status=Open
```

Vergleich ausführen und unruhige Felder (z. B. Zeitstempel, generierte IDs, `traceId`) ausnehmen:

```powershell
python -m tools.blackbox diff http://127.0.0.1:5001 http://127.0.0.1:5002 anfragen.txt --ignore createdUtc --ignore traceId --ignore items[].id
```

- `--ignore createdUtc` blendet den Feldnamen auf jeder Ebene aus; `--ignore items[].id` nur an diesem Pfad.
- **Sicherheit:** Der Code erzwingt `GET`. Steht `POST`, `PUT`, `PATCH` oder `DELETE` in der Liste, bricht das Werkzeug
  sofort mit Exit-Code `2` ab, bevor eine einzige Anfrage gesendet wird.
- Exit-Code `0` = alle Antworten gleich, `1` = Unterschiede in der Tabelle gefunden.

## 3. Wie die OpenAPI-Prüfung arbeitet

`schema.py` liest `openapi/tabularasa.json` (wird beim C#-Build automatisch erzeugt) und prüft jede HTTP-Antwort:
- Statuscode, `Content-Type`, Pflichtfelder (`required`), Typen (inkl. `null`-Unionen aus OpenAPI 3.1), `enum`,
  `format` für `uuid`, `date-time`, `int32`, `int64` sowie `additionalProperties`.
- Unbekannte Zusatzfelder in einer Antwort werden als **Hinweis** gesammelt (kein Abbruch), fehlende Pflichtfelder
  oder falsche Typen/Statuscodes schlagen fehl.
- **Keine stille Freigabe:** Taucht im OpenAPI-Dokument ein Schlüsselwort oder Format auf, das ASP.NET Core 10 bisher
  nicht nutzt (z. B. `oneOf`, `pattern`, `nullable`, `format: "email"`), meldet der Prüfer `"kann ich nicht prüfen"`
  und lässt den Test rot werden.

## 4. Dateien (jeweils in einer Minute lesbar)

| Datei | Aufgabe |
| --- | --- |
| `schema.py` | OpenAPI-3.1-Prüfer für das von ASP.NET Core 10 erzeugte JSON-Schema-Stück |
| `server.py` | Kleiner HTTP-Client + Start/Stop der C#-API auf freiem Port mit leerer SQLite-Datei |
| `diff.py` | GET-only-Vergleich zweier Basis-URLs mit Feldausschluss und Tabellenausgabe |
| `test_work_items.py` | HTTP-Tests für WorkItems (Lebenslauf, Fehleingaben, Paralleländerung, `%`/`_`, Seiten, 404) |
| `test_blackbox.py` | Offline-Tests für OpenAPI-Prüfer, GET-Zwang/Diff und Prozess-Aufräumen |
| `__main__.py` | Befehlszeile für `python -m tools.blackbox` |
