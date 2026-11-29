# DAQ Calibration Studio

Native Avalonia-Desktopanwendung für Kalibrierung, Verifikation und Funktionsprüfung der STM32H7-DAQ. Die sechs Arbeitsbereiche entsprechen dem Claude-Canvas: Übersicht, Geräte, Messdaten, Prüfabläufe, Berichte und Einstellungen.

## Start unter Windows

Voraussetzung für den bereitgestellten Windows-x64-Build ist Windows 10 (22H2) oder Windows 11. Der eigenständige Build enthält die .NET-Laufzeit. `DAQ.CalibrationStudio.App.exe` direkt aus dem vollständigen Publish-Ordner starten.

Die Anwendung startet im Hardwarebetrieb. Unter **Geräte** das passende Gerät auswählen, **Gerät suchen** und mit der bestätigten Schnittstelle **Verbinden**. Das Öffnen der Verbindung liest die Gerätekennung.

Automatische Prüfläufe benötigen eine angeschlossene DAQ und einen Prüfsignalgeber mit den zum Profil passenden Funktionen. Mit der geprüften FNIRSI-Firmware `0x0030` kann Studio Spannung und Aktivstrom einstellen, den Ausgang schalten und die Gerätewerte rücklesen.

## Geräte

| Gerät | Hardwarefunktion |
| --- | --- |
| STM32H7-DAQ | USB-CDC-Diagnose und Messwert-Snapshots, Analog- und RTD-Start/Stopp, Zählerstart. Mit passender Firmware sind Zweipunktkalibrierung, RTD-Typ und DI-Entprellzeit in der Geräteansicht einstellbar. |
| FNIRSI SG-004A | USB-Seriell, Eingangsmesswert und Sollwert. Mit Firmware `0x0030` sind Moduswechsel, Spannung, Aktivstrom und Ausgangsschaltung per Registerrücklesung geprüft. |
| OWON DGE1060, DGE2035, DGE2070 und DGE3062 | Modellgeprüfte SCPI-Befehle über USBTMC/VISA. Am DGE2035 wurden beide Kanäle, die vier im Studio bedienbaren Signalformen sowie linearer und logarithmischer Sweep geprüft. |
| PeakTech P 1400 | USB-Bildschirmkurven, Tiefenspeicher beider Kanäle, BMP-Bildschirmabzüge, Kanal- und Erfassungseinstellungen sowie Einzeltrigger. Bandbreite und Vertikalauflösung betragen 5 MHz und 8 Bit. |

Den Anschluss, die optionalen Herstellertreiber, den historischen Hardware-Nachweis und die exakten Einschränkungen pro Funktion beschreibt die [Geräteintegration](docs/instruments/README.md).

## Entwicklung

.NET 10 SDK und Windows x64. Die Projekte kompilieren und testen ohne angeschlossene Messgeräte.

```powershell
dotnet restore
dotnet build -c Release
dotnet test -c Release --no-build
dotnet run -c Release --project src/DAQ.CalibrationStudio.App
```

Release erstellen mit `pwsh -File tools/Publish-Windows.ps1`. Der Standardpfad ist `artifacts/publish/win-x64`. Das Repository enthält den Quellcode und die Schnittstellenadapter. Eine Treiberinstallation für den Hardwarebetrieb erfolgt über die jeweilige Geräteumgebung.

Standarddatenordner `%LOCALAPPDATA%\DAQ Calibration Studio`. Mit `--data-dir "C:\Pfad\Testdaten"` lässt sich ein isolierter Prüfdatensatz verwenden. SQLite speichert Prüfläufe und Profile, CSV-Dateien enthalten aufgezeichnete Messblöcke und JSONL protokolliert Ereignisse. Bereits vorhandene simulierte Prüfläufe bleiben in der Historie als solche gekennzeichnet.

## Projektstruktur

| Verzeichnis | Aufgabe |
| --- | --- |
| `src/DAQ.CalibrationStudio.App` | Avalonia-Views, MVVM, Desktopintegration und Benutzerführung |
| `src/DAQ.CalibrationStudio.Domain` | Kanalkatalog, Prüfprofile, Korrekturen, Berechnungen und Messdaten |
| `src/DAQ.CalibrationStudio.Application` | Geräteschnittstellen, Messdatenpuffer, Laufsteuerung und Freigabe |
| `src/DAQ.CalibrationStudio.Instruments`, `src/DAQ.CalibrationStudio.Daq` | Reale Gerätetreiber, Firmware- und USB-Anbindung |
| `src/DAQ.CalibrationStudio.Simulation` | Prüfstand für automatisierte Tests |
| `src/DAQ.CalibrationStudio.Infrastructure` | SQLite, versionierte Datenhaltung, CSV und PDF |
| `tests` | Rechen-, Ablauf-, Persistenz-, Treiber- und UI-Tests |

[Architektur](docs/architecture/README.md) · [Prüfablauf und Berechnung](docs/calibration/README.md) · [UI-Design](docs/ui/design.md) · [Daten und Berichte](docs/development/data.md) · [Validierung](docs/development/validation.md)
