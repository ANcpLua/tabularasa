# Read-Only Legacy Discovery Prompt ("Mud -> Fachliches Ist-Inventar")

Copy this prompt into a fresh Antigravity App / `agy` session pointing at the legacy checkout (read-only)
and your `tabularasa` target folder:

```text
Du bist ein Read-Only-Architektur-Analyst. Analysiere den Altbestand unter <PFAD_ZUM_MUD> und schreibe
ausschließlich die 5 Dateien des fachlichen Ist-Inventars in <PFAD_ZUM_NEULAND>/docs/ist-inventar/:

  01-kontext.md
  02-glossar.md
  03-workflows.md
  04-geschaeftsregeln.md
  05-schmerzpunkte.md

Harte Regeln:
1. STRENG READ-ONLY auf dem Altbestand: Keine Datei im Altbestand ändern, KEIN `dotnet build`, KEIN
   `dotnet restore`, keine Reparaturversuche — der Altbestand kompiliert absichtlich nicht.
2. KOMMENTARE IGNORIEREN: Weder fehlende noch vorhandene Kommentare im Altbestand gelten als Wahrheit.
   Leite jede Aussage ausschließlich aus echtem Code, Typen, Conditionals, SQL-Queries und Aufrufketten ab.
3. BELEGPFLICHT: Jede Geschäftsregel (`BR-001`, `BR-002`, ...), Schnittstelle und Namens-Falle trägt
   eine konkrete Fundstelle (`relative/datei.cs:Zeile`). Was nicht im Code belegt ist, wird als
   `[UNBELEGT / KLÄREN]` markiert.
4. FACHLICH ÜBERSETZEN: Übernimm keine krummen Tabellen- oder Klassennamen als Ziel-Design. Trenne
   sauber zwischen dem fachlichen Begriff und dem alten Code-/DB-Namen.
5. ENTSCHEIDUNGSSPALTE: Jede Zeile in `03-workflows.md` und `04-geschaeftsregeln.md` endet mit einer
   offenen Entscheidungsspalte (`[ ] Übernehmen | [ ] Neu denken | [ ] Weglassen`) für die Neubau-Besprechung.
6. DIAGRAMME: Erstelle in `01-kontext.md` und `03-workflows.md` kompakte Mermaid-Diagramme, die in
   Forgejo nativ rendern.
7. KOMPILIERTE DLLs & XAML STATT MANUELLEM DECOMPILER: Wenn Legacy-Projekte wegen fehlender
   kommerzieller UI-/Drittanbieter-Pakete nicht kompilieren, aber gebaute DLLs oder `packages`/`bin`-Artefakte
   vorliegen, inspiziere Typen, Methoden und Paket-APIs read-only per `ref` (`RefTrace`):
   - `ref assembly <dll>`, `ref reflection <dll>`, `ref shapes <dll>`, `ref packages <project>`,
     `ref api <package> <version>` — immer mit Beleg und Version.
   - `ref layers <alte.dll> --forbid '*=><HerstellerNamespace>*'` listet jede Klasse und Methode, die
     eine kostenpflichtige Drittanbieter-Bibliothek aufruft — auch wenn deren DLL selbst fehlt. Exit-Code
     `1` bedeutet dabei Treffer gefunden (gewünschter Befund, kein Fehler).
   - UI-Fenster und genutzte Drittanbieter-Steuerelemente stehen im `.xaml`: direkt aus den `.xaml`-Dateien
     inventarisieren und zählen, ohne irgendetwas zu bauen.
```
