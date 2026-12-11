# Validierung

Die Software baut auf .NET 10. Die Release-Tests verwenden simulierte Geräte und synthetische Protokollantworten. Für die automatisierten Tests sind keine Hersteller- und USB-Treiber erforderlich.

| Prüfpfad | Abdeckung |
| --- | --- |
| Kalibrierung | Offset, Gain, lineare Regression, Toleranzen, Einheiten und Stabilität. Vollständige Spannungs-, Strom-, Frequenz- und Digitalprüfung, Speichern, Pause, Abbruch und Geräteausfall. Explizite Freigabe, Rücklesen, Rücksetzung und zusammenhängende A/B-Frequenz im Simulator. |
| Persistenz und Bericht | SQLite-Neustart, unveränderliche Laufdaten, Profilrevisionen, Freigabeprotokoll und Dateiexporte. PDF-Tests mit Mehrseitenumbruch. |
| Geräteprotokolle | Übernommene FNIRSI- und OWON-Fälle, synthetische Adapterantworten für die USB-Anbindung und Python-Testfälle für PeakTech. |
| Avalonia | Headless-Tests gegen die produktive Composition Root und native Ansichten. Navigation, Theme, Messwerte, Gerätefunktionen, Start, Abbruch, Freigabe und gespeicherte Berichte. |

## Prüfen und veröffentlichen

```powershell
dotnet restore
dotnet build -c Release
dotnet test -c Release
python -B -m unittest discover -s tests/DAQ.CalibrationStudio.Protocol.Tests -p test_peaktech_bridge.py
pwsh -File tools/Publish-Windows.ps1
```

Für reproduzierbare Vergleichsbilder optional `DAQ_UI_QA_DIR` auf einen lokalen Ausgabeordner setzen und die App-Tests starten. Die Tests rendern alle sechs Arbeitsbereiche in Hell und Dunkel bei 1280 × 800 und 1920 × 1080 aus echten Avalonia-Controls. Screenshots und Messdaten sind lokale Artefakte. Geprüft wurde unter Windows 11 Pro x64. Der Windows-10-Lauf war in dieser Umgebung nicht verfügbar.

## Hardwareabnahme

Die Studio-Adapter wurden offline geprüft. USB-Suche, Identifikation, Rücklesen der Einstellungen und simultan sichtbare Bildschirmkurven für CH1 und CH2 wurden zusätzlich mit einem angeschlossenen PeakTech P 1400 getestet. Die beiden Bildschirmkurven werden nacheinander gelesen. Die [Geräteintegration](../instruments/README.md) führt den Prüfstand und die noch offenen Hardwaretests auf. Der dokumentierte FNIRSI-Schaltpfad für Firmware `0x0030` ist Teil der geführten Verifikation. Ausstehend sind deren Abnahme mit der DAQ, ein unabhängiger elektrischer Stromnachweis und ein verifizierter externer Prüfadapter für automatische Kanalwechsel. Die aktuell über USB zugänglichen DAQ-Daten sind Diagnosesnapshots. Ein gerätezeitgestempelter Ethernet-Datenstrom und frei beschreibbare Studio-Koeffizienten erfordern eine passende Firmware-Schnittstelle.

## Offline-Regressionsprüfungen

Die Testfälle in `OfflineWorkflowTests` decken den Start mit vier virtuellen Geräten, die Identifikation, geführte analoge Verifikation mit synthetischem USB-Protokoll, Ablehnung beim Kanalwechsel, Export angehaltener Daten, Unterbrechungen und Zählraten ab. Die Protokolltests prüfen unter anderem den Schutz vor einem zwischen Freigabe und Speichern geänderten Kalibrierstatus. Die Berichtstests prüfen Firmware-Aufnahmen getrennt von einer Toleranzbewertung.

Für die Abnahme auf Windows die Testbefehle oben mit den Originalschriften und der Windows-SQLite-Bibliothek ausführen. Anschließend die echte DAQ und die eingesetzte Firmware am Prüfstand prüfen. Bei Verbindungsverlust oder fehlender Abschaltbestätigung kann ein Ausgang aktiv bleiben. Den tatsächlichen Zustand am Gerät kontrollieren.
