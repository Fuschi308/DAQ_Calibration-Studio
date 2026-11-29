# Geräteschnittstellen

Der Hardwaremodus startet ohne aktive Sitzungen. Die Gerätesuche liefert COM-Kandidaten, VISA-Ressourcennamen oder die USB-Seriennummer des PeakTech. Erst **Verbinden** spricht das ausgewählte Ziel mit dem jeweiligen Protokoll an. Bei FNIRSI stammt die Modellangabe aus der Gerätekonfiguration. OWON, PeakTech und DAQ prüfen eine Modellkennung aus der Geräteantwort.

| Gerät | Studio-Schnittstelle | Hardwareprüfung am 29. November 2026 |
| --- | --- | --- |
| FNIRSI SG-004A | 9600 8N1, Registerrahmen mit CRC, Eingang, Sollwert, Moduswechsel und Ausgangsschaltung mit Firmware `0x0030` | COM3. Eingangswert, Moduswechsel, Spannungs- und Aktivstromsollwert sowie EIN/AUS-Rückmeldung des Geräts. |
| OWON DGE1060, DGE2035, DGE2070, DGE3062 | USBTMC/VISA, Sinus, Rechteck, Puls, Rampe, Frequenz, Vpp, Offset, Phase, Puls-Tastgrad, High-Z/50 Ω und Frequenz-Sweep | DGE2035 V1.0.4.7.0. Vier Signalformen auf beiden Kanälen programmiert und rückgelesen. Beide Ausgänge geschaltet, linearen und logarithmischen Sweep gestartet und gestoppt. |
| PeakTech P 1400 | SCREEN-Min/Max, Tiefenspeicher, BMP, Kanal- und Erfassungseinstellungen, Einzeltrigger | P 1400 V1.2.1. 760 Min/Max-Paare und 10.000 Tiefenspeicherwerte je Kanal. BMP mit 800 × 480 Pixeln. |
| STM32H7-DAQ RevB | USB CDC, Protokoll 1, Identifikation, Diagnose, explizites Start/Stopp, Analog-/RTD-/Digital-Snapshots und Rohzähler | Die DAQ war außerhalb dieses Messgerätetests. |

## FNIRSI SG-004A · USB / COM

Den COM-Port des SG-004A zuordnen. Dieser Prüf-PC meldet das Gerät als **COM3** unter `0483:5740`. Die USB-ID kann auch bei anderen STM32-Geräten auftreten. Beim Verbinden zeigt Studio das Firmwarewort aus Register 40001 an.

Firmware `0x0030` übernimmt bei ausgeschaltetem Ausgang die Modusbefehle `0x0100` und `0x0200` in Register 40003 und meldet Aktivstrom als `0x0101` und Spannung als `0x0201` zurück. Register 40008 meldet AUS als `0x0101` und EIN als `0x0102`. Studio prüft nach der Schreibquittung den rückgelesenen Wert. Die Oberfläche verwendet V und mA. Register 40006 verwendet bei dieser Firmware mV und µA. Ein Rohwert von 50 entspricht im Spannungsmodus 0,050 V. Der Treiber unterstützt Sollwerte von 0 bis 24 V bzw. mA.

Studio zeigt den Eingangswert aus 40004 und den Ausgangssollwert aus 40006 separat an. Bei Firmware `0x0030` erscheint der Eingang als Registerwert, bis seine Skalierung mit einem bekannten Eingangssignal geprüft ist. Schaltstatus und Sollwert stammen aus den Registern. Ein unabhängiger Referenzmesswert kommt vom angeschlossenen Prüfaufbau. Die Fernschaltung ist für Firmware `0x0030` freigegeben.

Beim elektrischen Funktionstest lieferte der PeakTech an CH2 für die Sollwerte 1 V und 2 V am BNC Änderungen von 0,096 V und 0,198 V gegenüber 0 V bei eingeschaltetem FNIRSI-Ausgang. Mit 10:1 ergeben sich daraus 0,96 V und 1,98 V. Nach AUS zeigte CH2 wieder den Ausgangspegel der Messung vor dem Einschalten. Aktivstrom wurde mit 4,000 mA bei AUS programmiert und rückgelesen. Die elektrische Strommessung an einem Lastwiderstand steht aus.

Die Register- und Rahmenreferenz stammt aus dem Herstellerhandbuch V0.2. Für 9600 8N1, den Registerrahmen und die angenommenen Moduscodes diente zusätzlich der gepinnte Wirenboard-Stand als unabhängige Protokollreferenz. Der lokale C#-Treiber wurde im Vorprojekt eigenständig geschrieben. Python-Fremdcode von Wirenboard wurde wegen der ungeklärten Lizenzlage nicht übernommen. [Herstellerhandbuch V0.2](https://www.docs.beti.com.tr/FNIRSI/SG-004A/SG-004A-Datasheet.pdf) · [Untersuchter Wirenboard-Stand](https://github.com/wirenboard/fnirsi-sg004a/tree/daaad7590d85307c53e009e7d3135a7f935ded43)

## OWON DGE · USBTMC / VISA

Erfordert Windows mit vorhandener VISA-Laufzeit in passender Prozessarchitektur und funktionierendem USBTMC-Treiber. Die Anwendung sucht die systemweite VISA-Bibliothek und listet USB-INSTR-Ressourcen. Am DGE2000 unter **Utility → USB Dev** den Modus **USB TMC** wählen. Beispielsyntax: `USB0::0x1234::0x5678::SERIENNUMMER::INSTR`. Die Modellwahl erfolgt per `*IDN?`. `viOpen` fordert exklusiven Zugriff an. Die App installiert keine Treiber. [VISA-Suche](https://www.ni.com/docs/en-US/bundle/ni-visa-api-ref/page/ni-visa-api-ref/vifindrsrc.html) · [VISA-Sitzung und Sperren](https://www.ni.com/docs/en-US/bundle/ni-visa-api-ref/page/ni-visa-api-ref/viopen.html)

Die Kanalparameter verwenden Hz, Vpp, V, Grad und Prozent. Einstellbar sind 50 Ω und High-Z für die Pegelskalierung. Die Grenzprüfung berücksichtigt Signalform, Modell, Frequenz, Amplitude, Offset und Lastanzeige. Beim DGE2035 mit V1.0.4.7.0 prüft Studio den Modulationsstatus einzeln über Sweep, AM, FM, PM, Burst und FSK. Bei einer leeren Antwort auf eine rücklesbare Einstellung wiederholt Studio die Abfrage einmal. Die Puls-Signalform wird von dieser Firmware als `PULS` gemeldet. Das Hardwarepanel bietet Sinus, Rechteck, Puls und Rampe.

Vor einer Neukonfiguration liest der Adapter OFF zurück. Er prüft die programmierten Einstellungen vor dem Einschalten, danach den gemeldeten Zustand. Beim Sweep prüft er Start, Ende, Dauer und linearen oder logarithmischen Modus. Der vorhandene Treiber aktiviert den validierten Festträger kurz vor dem Sweep-Start. Stopp schaltet den zugehörigen Ausgang aus. Ein verifizierter Ausgangszustand setzt eine antwortende Sitzung voraus. Bei Verbindungsverlust kann der Ausgang aktiv bleiben. Das gilt auch bei Zeitüberschreitung während eines nativen VISA-Aufrufs. Der Transport wartet dessen begrenzte I/O-Frist ab.

Mit dem P 1400 wurden auf CH1 1.000,0 Hz und auf CH2 1.997,1 Hz bei OWON-Sollwerten von 1.000 Hz und 2.000 Hz erfasst. Beide OWON-Ausgänge meldeten nach dem Test AUS.

Die VISA- und SCPI-Antworten müssen am jeweiligen Modell geprüft werden. Studio adressiert beim DGE1060 ausschließlich CH1. Das Programmierhandbuch nennt DGE2000. DGE3062 verwendet im Studio ein eigenes konservatives Profil für die gemeinsame dokumentierte Teilmenge. Dynamische A/B-Quadratur erfordert einen Nachweis phasenstarrer Frequenzänderungen. Die spätere RS422-Leitungstreiberstufe gehört zum externen Aufbau. [OWON-Programmierhandbuch](https://www.owon.co.jp/download/01a11fa0-84c7-7dbf-894c-c655b032c508/)

## PeakTech P 1400 · USB Bulk

Über **Geräte → PeakTech P 1400 → Gerät suchen** die USB-Seriennummer ermitteln und mit **Verbinden** öffnen. Die App prüft den USB-Endpunkt und liest die P-1400-Modellkennung.

Am 20. November 2026 wurden unter Windows 11 mit dem Studio-Adapter drei Bildschirmaufnahmen von einem P 1400 mit Firmware V1.2.1 geprüft. Beide Kanäle lieferten je Aufnahme 760 gültige Min/Max-Paare. Die Zeitbasis betrug 500 µs/div. Die Rücklesung der Einstellungen vor und nach der Messung war identisch. Die USB-Sitzung wurde anschließend freigegeben. Die Hardwareprobe vom 29. November 2026 bestätigte die USB-Suche, die Einstellungen und eine weitere Aufnahme mit je 760 Punkten auf beiden Kanälen.

Erfordert Windows mit vorhandenem libusb-win32-Treiber, `libusb0.dll` in der Systemarchitektur des Python-Prozesses und installiertem Python 3.10 oder neuer. Die Anwendung sucht eine vorhandene `python.exe` im PATH oder in der Bestandsliste des Python-Launchers. Optional die vorhandene Datei mit `DAQ_CALIBRATION_PYTHON` als vollständigen Pfad angeben. Die Python-Brücke nutzt die Standardbibliothek. Es sind keine pip-Pakete erforderlich. DS_Wave vor dem Verbinden schließen. Bei mehreren Geräten mit derselben USB-ID berücksichtigt die Suche den Produktstring sowie das passende Bulk-Interface. Die Auswahl erfolgt über die Seriennummer. Die explizit ausgewählte USB-Seriennummer, VID/PID `5345:1234`, Interface mit Bulk `01/81` und Modellkennung müssen passen.

Die Anwendung übernimmt Fenster-Zeitbasis, vertikale Skala, Offset und Tastkopffaktor aus dem Geräteheader. `SCREEN` enthält ein Max/Min-Paar je Bildschirmposition. An beiden Kanälen wird die Hüllkurve dekodiert. Die Mittellinie dient der Anzeige. Zeitnull ist der Fensteranfang. Die beiden Blöcke werden nacheinander abgefragt. Eine garantierte gleichzeitige Erfassung zwischen den Kanälen oder ein exakter Triggerzeitpunkt kann daraus nicht abgeleitet werden. Hüllkurven liefern Extremwerte. Für berechnete Mittelwerte, RMS, Tastgrad und Phase ist die Aussagekraft durch Fenster, Quantisierung, fehlende Zeitordnung im Paar und möglichen Kanalversatz begrenzt. Bei invertierten Kanälen und abweichenden Fensterformaten schlägt die Dekodierung mit einem Hinweis fehl.

Im Modus **Run** lassen sich Zeitbasis, Kopplung, Vertikalskala, Tastkopffaktor und Erfassungsmodus ändern. Die programmierbaren Zeitbasen sind 5, 50, 100 und 500 µs sowie 1 und 2 ms je Division. Die geprüften Vertikalskalen sind 0,2, 0,5 und 1 V je Division vor Tastkopffaktor. Auslesen ist mit weiteren Einstellungen möglich. CH1-Sichtbarkeit am Frontpanel einstellen. Ein Einzeltrigger wartet je nach Eingangssignal auf die gewählte Flanke.

Für **Tiefenspeicher lesen** zuerst die Erfassung stoppen. Studio liest den gemeinsamen Block für beide aktiven Kanäle und verwendet die im Speicherheader gemeldete Abtastrate. Der CSV-Export kennzeichnet `SCREEN` oder `DEPMEM`. **Bildschirm als BMP speichern** ruft den originalen Bildschirmabzug ab. Die Dekodierung setzt nicht invertierte Kanäle voraus. Eine metrologische Abnahme von Pegeln und Phase erfordert einen Referenzaufbau. [P-1400-Handbuch](https://www.peaktech.de/media/e3/ff/2b/1739280169/PeakTech_1400-1404_02-2025_EN.pdf)

## STM32H7-DAQ RevB · USB CDC

Den im Geräte-Manager zugeordneten CDC-Port auswählen. USB nutzt DTR, ASCII-Zeilen mit LF und 500 ms Antwortfrist. Sitzungsstart liest `*IDN?` und erwartet `model=DAQ hw=B proto=1`. Firmwareflags `control=1` und `readings=1` schalten die zugehörigen Funktionen frei. Die Verbindung startet die Erfassung nicht. Der erste Start erfordert eine bewusste Aktion und die Freigaben der Firmware. Der Firmware-Standardbuild hält die Erfassung gesperrt. Beim USB-Verlust kann die Erfassung auf dem Board weiterlaufen. Nach Wiederverbindung den Zustand prüfen.

- `MEAS:ANALOG?` liefert den jüngsten für die USB-Abfrage gültigen Messsatz von V1–V3 und I1–I3. Die Rohcodes sind vorzeichenbehaftete 24-Bit-Werte. Die Werte in V bzw. mA sind bereits mit der Firmwarekalibrierung berechnet. Der USB-Snapshot überträgt keine vorher skalierten Werte ohne Korrektur. Ungültige Werte bleiben leer.
- `MEAS:RTD?` liefert RTD1–RTD4 in Ω und °C. Das Studio-Messwertmodell verwendet Widerstand. Die Firmware prüft Alter und Gültigkeit je Kanal. Die Produktkonfiguration erlaubt RTD-Typen PT100 und PT1000 jeweils in Vierleiterverdrahtung.
- `MEAS:IO?` liefert DI1–DI8, sofern gültig, und Zähler für den Encoder sowie HSC4–HSC6. Vollständige Zählerstände, Übererfassung, empfangene und produzierte Frames stehen im USB-Adapter als Diagnosewerte zur Verfügung. Ein Zählerstand ist keine Frequenzmessung. In Frames ohne passenden Datentyp bleibt der Anzeigewert leer.
- Der PC vergibt Zeit und Sequenz der vollständigen Abfrage aus drei Gruppen. Die Firmware liefert keinen gemeinsamen Gerätezeitstempel für diese Snapshots. Geräteframes oder Paketverluste lassen sich damit nicht rekonstruieren.
- Mit einer Firmware, die `cal=1` meldet, führt die DAQ-Geräteansicht durch den geräteinternen Zweipunktentwurf. Analog- und RTD-Erfassung vorher stoppen. In der Kanalübersicht den Analogeingang wählen, eine bekannte Referenz anlegen und den Wert für Punkt 1 und Punkt 2 in V bzw. mA eingeben. Bei leerem EEPROM sind alle sechs Kanäle erforderlich. Nach dem Speichern liest Studio die neue Kalibriergeneration zurück.
- Bei `cfg=1` liest die Geräteansicht Entprellzeiten und RTD-Typen. **Aktiv übernehmen** ändert den Arbeitssatz. **Im EEPROM speichern** schreibt diesen nach Bestätigung dauerhaft. **EEPROM-Werte laden** stellt den gespeicherten Satz wieder her. ADC und RTD müssen für Änderungen gestoppt und der Kalibrierentwurf geschlossen sein.
- Ein Befehl für den vollständigen aktiven Koeffizientensatz oder zur Übertragung frei berechneter Studio-Koeffizienten fehlt. Der reale Adapter sperrt deren Übernahme. Das gilt auch für Umschaltrouting und Digitalausgänge.
- Ethernet-Rohdatenstreaming befindet sich noch in der Firmware-Entwicklung. `DAQ1` ist das Format eines Offline-Encoders. Der vorhandene TCP-Sendebaustein ist im geprüften Firmwarestand weder mit Netzwerkstack und Netzwerkschnittstelle noch mit dem Messdatenring verbunden. Das Studio behandelt USB als Diagnose- und Snapshot-Transport mit deutlich weniger als 8.000 Samples/s je Kanal.

[Firmware-USB-Protokoll](https://github.com/Fuschi308/DAQ_STM32_Firmware/blob/eeb10c8f959628d4d2e61baf76ead38cf0a65a2b/docs/service_protocol.md) · [Firmware-Encoder und TCP-Stand](https://github.com/Fuschi308/DAQ_STM32_Firmware/blob/eeb10c8f959628d4d2e61baf76ead38cf0a65a2b/README.md)

## Quellen im Projekt und Übernahme

| Ausgangsquelle | Übernommene Dateien und Anpassungen |
| --- | --- |
| `FNIRSI Schnittstelle/src/Fnirsi.SG004A/` | `FnirsiClient.cs`, `IByteTransport.cs`, `SerialByteTransport.cs`, `SgProtocol.cs` liegen unter `Instruments/Fnirsi/`. Das Verhalten bei Portentfernung während Abbruch wurde angepasst. `FnirsiDevice.cs` ist der Studio-Adapter. `ProtocolTests.cs` und `SimulatedByteTransport.cs` stammen aus den Test- und Simulatorordnern des Vorprojekts. |
| `OWON Schnittstelle/src/Owon.DGE/` | `OwonDgeClient.cs` und `VisaUsbTmcTransport.cs` liegen unter `Instruments/Owon/`. Ergänzt wurden VISA-Suche und exklusives Öffnen, automatische Auswahl geprüfter Modellprofile und Rücklesen der Sweep-Parameter. `OwonDevice.cs` implementiert die Studio-Sitzung. `OwonSimulatorTransport.cs` stammt aus dem Simulatorprojekt. Die 24 ursprünglichen Console-Testfälle laufen als xUnit-Fälle. |
| `PeakTech Schnittstelle/python/` | `peaktech_p1400.py` und `libusb0_windows.py` sind unter `Instruments/PeakTech/` gebündelt. Ergänzt wurden kanalbezogene Dekodierung, 64-Byte-Headerauftakt mit anschließend größenbegrenztem Lesen und Deskriptorsuche. Die persönliche USB-Seriennummer wurde entfernt. `studio_bridge.py` verbindet das Protokoll mit dem .NET-Adapter `PeakTechDevice.cs`. |
| `Integration/src/Calibration.Instruments.Abstractions/` und `Integration/device-interfaces.md` | Gemeinsame Verträge für Sitzungen, Capability, Signalsteuerung und Trennung von Referenz und Sollwert waren die Architekturgrundlage. Die Studio-Verträge leben in `Application/DeviceContracts.cs`. Die Integration benötigt das frühere Projekt zur Laufzeit nicht. |
| `DAQ_Service_Tool/src/Daq.Service.Protocol/` | `ILineTransport.cs`, `ProtocolFields.cs`, `SerialLineTransport.cs`, `ServiceClient.cs` und `ServiceProtocol.cs` wurden aus dem Nutzer-Repository übernommen. `UsbDaqDevice.cs` bindet die für Studio benötigten Abfragen an die gemeinsamen Verträge an. [Service-Tool-Quellstand](https://github.com/Fuschi308/DAQ_Service_Tool/tree/b48dec1c5fb43d8ac20a3eaa0a40cfe5e8c105c3/src/Daq.Service.Protocol) |

Die Originalordner und Firmware blieben unverändert. Herstellerbibliotheken, Geräteinstallationspakete und aufgezeichnete Hardwaredaten gehören nicht zu diesem Repository. Die Vorarbeiten enthalten keine separat ausgewiesene Lizenz für die lokalen Eigenimplementierungen. Die hier übernommenen Dateien sind der im Entwicklungsauftrag genannte Projektquellcode. `System.IO.Ports` wird als NuGet-Abhängigkeit verwendet. Die Testtransporte und öffentlichen Testdaten verwenden synthetische Antworten.

## Reproduzierbare Offline-Prüfung

```powershell
dotnet test tests/DAQ.CalibrationStudio.Protocol.Tests/DAQ.CalibrationStudio.Protocol.Tests.csproj -c Release
python -B tests/DAQ.CalibrationStudio.Protocol.Tests/test_peaktech_bridge.py -v
```

Die Tests benötigen weder Messgeräte noch VISA- oder libusb-Treiber. Vor realer Freigabe sind die beschriebenen Funktionen an den eingesetzten Modellen, mit bekannten Referenzen und definiertem mechanischem und elektrischem Aufbau zu prüfen.
