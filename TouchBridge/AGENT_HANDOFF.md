# Ubergabe fur den nachsten Agent

Stand: 2026-12-09

## Projekt und Ziel

TouchBridge ist eine WPF-App fur Windows 11. Ein PC dient als Empfanger, ein anderer als Touch-Controller fur Windows und Autodesk Fusion.

Ziel der juengsten Aenderungen: hochwertige, dunkle, trackpad-zentrierte Oberflaeche, moeglichst einfache Verbindungseinrichtung und Erhalt aller bisherigen Funktionen.

## Aktueller Verifikationsstatus

- .NET 9 SDK `9.0.321` ist ohne Administratorrechte unter `%USERPROFILE%\.dotnet` installiert.
- `dotnet build .\TouchBridge\TouchBridge.csproj -c Debug --no-restore`: am 2026-12-09 erfolgreich, 0 Warnungen, 0 Fehler.
- `dotnet build .\TouchBridge\TouchBridge.csproj -c Release --no-restore`: am 2026-12-09 erfolgreich, 0 Warnungen, 0 Fehler.
- Der Build kompiliert die aktive WPF-Ansicht und ihre Eventhandler erfolgreich.
- Die Debug- und Release-Builds wurden nach den Laufzeitkorrekturen erneut erfolgreich ausgeführt.
- Der Verbindungscode wird zusätzlich auf exakt sechs ASCII-Ziffern und constant-time-Vergleich geprüft.
- Zwei-Finger-Rechtsklick in der Bildschirmvorschau und Fusion-Pan wurden ergänzt/korrigiert.
- Die Empfänger-Verarbeitung meldet unerwartete Zustands-/Bestätigungsfehler kontrolliert.
- Die aktuelle Debug-EXE ist nicht signiert (`Get-AuthenticodeSignature`: `NotSigned`).
- Der Registry-Wert `VerifiedAndReputablePolicyState=1` zeigt Smart App Control im Durchsetzungsmodus.
- Code-Integrity-Ereignisse 3033 und 3077 protokollieren eine Blockierung wegen nicht erfuellter „Enterprise signing level requirements“ (Policy-ID `0283ac0f-fff1-49ae-ada1-8a933130cad6`). Dieser Wortlaut allein beweist keine Firmenverwaltung. `dsregcmd /status` meldet keine Azure-, Domain- oder Workplace-Anmeldung; `CiTool --list-policies` konnte wegen fehlender Berechtigung nicht ausgelesen werden.
- Die nicht signierte App wird auf diesem PC durch Code Integrity blockiert. Microsoft dokumentiert, dass Smart App Control unbekannte/nicht vertrauenswuerdige Apps blockiert; akzeptierte Apps koennen von Microsofts App-Intelligence erkannt oder mit einem Zertifikat einer CA aus dem Microsoft Trusted Root Program signiert sein.
- Fensterstart und Touch-/Netzwerk-Laufzeitverhalten sind nicht verifiziert. Einen Wechsel der Windows-Schutzoption nur nach bewusster Entscheidung des Benutzers vornehmen; keine verdeckten Umgehungen verwenden.

## Dateien und Aenderungen

- `App.xaml`: startet jetzt `MainWindowPremium.xaml`.
- `TouchBridge.csproj`: schliesst die alten, defekten XAML-Dateien von der WPF-Seitenerzeugung aus.
- `MainWindowPremium.xaml`: hochwertiges, dunkles Apple-Glass-Trackpad-UI; eigene Titelleiste; kompakte Verbindungsleiste; Windows-/Fusion-Modi; ausklappbares Bedienfeld; Bildschirmvorschau; komplette Windows-Shortcuts, Navigationstasten, Medien-/Helligkeitstasten, App-Launcher und PC-Aktionen; Zertifikatsfingerabdruck.
- `MainWindow.xaml.cs`:
  - Wechsel auf Empfangen startet den Receiver automatisch.
  - Verbindungseinrichtung merkt sich die letzte Ziel-IP in `%APPDATA%\TouchBridge\settings.json`.
  - Code-Einfuegen verlangt genau einen sechsstelligen Zahlencode aus der Zwischenablage.
  - Empfaenger-IP und Verbindungscode koennen kopiert werden.
  - Der SHA-256-Fingerabdruck wird wieder im Empfaenger-Bedienfeld angezeigt.
  - Ein fehlgeschlagener Receiver-Start entsorgt das temporaere Zertifikat.
  - Touch-Ereignisse auf Controls im Bedienfeld werden nicht als Trackpad-Gesten behandelt.
- `README.md`: Verbindungsablauf und Position des Bedienfelds aktualisiert.
- `AGENT_HANDOFF.md`: diese Uebergabe.

## Noch defekte, alte Dateien

Diese Dateien sind im Arbeitsverzeichnis 0 Byte und weiterhin vorhanden:

- `TouchBridge/MainWindow.xaml`
- `TouchBridge/MainWindowSurface.xaml`
- `TouchBridge/MainWindowView.xaml`

Zugriffe auf sie meldeten Windows-Fehler 1392 („Datei oder Verzeichnis ist beschaedigt und nicht lesbar“). Loesch-/Verschiebeversuche mit `Remove-Item`, `Move-Item` und `ren` schlugen fehl. Keine davon ist die aktuelle Startansicht. Die Projektdatei schliesst sie aus; der erfolgreiche Debug-Build bestaetigt, dass der aktuelle Projektpfad funktioniert.

Die Beschaedigung wurde nicht diagnostiziert oder repariert. Die Dateien werden durch `Page Remove` in `TouchBridge.csproj` von der WPF-Seitenerzeugung ausgeschlossen; Debug- und Release-Builds sind erfolgreich. Keine Dateisystemreparatur wie `chkdsk` ausfuehren, ohne dass Benutzer/IT diese explizit freigeben.

## Fehler und blockierte Schritte

### SDK-Installation

- Anfangs waren `dotnet` und `msbuild` nicht im PATH oder in ueblichen Installationspfaden.
- Der systemweite `winget`-Installationsversuch fuer Microsoft .NET SDK 9 endete mit Exitcode `1602` (abgebrochener Installer). Der Benutzer hat keine Administratorrechte.
- Erfolgreiche Loesung ohne Adminrechte: offizielles `dotnet-install.ps1` in `%TEMP%` ausgefuehrt und SDK 9.0.321 nach `%USERPROFILE%\.dotnet` installiert.
- Den dotnet-Aufruf bei Bedarf mit vollem Pfad ausfuehren:

  ```powershell
  & "$env:USERPROFILE\.dotnet\dotnet.exe" build .\TouchBridge\TouchBridge.csproj -c Debug
  ```

### App-Start

- Direkter Start von `bin\Debug\net9.0-windows\TouchBridge.exe` wurde durch Windows Code Integrity blockiert. Smart App Control ist laut Registry-Wert aktiv; die EXE ist nicht signiert. Ereignisse 3033/3077 nennen „Enterprise signing level requirements“, was allein keine Firmenverwaltung beweist:

  > did not meet the Enterprise signing level requirements

- Wenn Smart App Control aktiv bleiben soll, muss die App entweder von Microsofts App-Intelligence als vertrauenswuerdig erkannt oder mit einem Zertifikat einer CA aus dem Microsoft Trusted Root Program signiert sein. Dieses Repository enthaelt kein solches Zertifikat.
- Der fruehere Test `dotnet.exe TouchBridge.dll` wurde nach fuenf Sekunden beendet und lieferte `-1073741510`; das bestaetigt keinen erfolgreichen Fensterstart. Diesen Weg nicht als Umgehung der Code-Integrity-Richtlinie verwenden.
- Fuer die Windows-Einstellung siehe **Windows-Sicherheit > App- und Browsersteuerung > Smart App Control**. Eine Aenderung daran nur nach Abwaegung des Sicherheitsverlusts vornehmen.

### Git

- Das Verzeichnis enthaelt keinen initialen Commit; Git zeigte `current branch 'main' does not have any commits`.
- Ein erster Git-Status hatte ausserdem `dubious ownership` gemeldet. Fuer dieses Verzeichnis wurde `git config --global --add safe.directory D:/engeneringdream` gesetzt.
- Der Git-Zustand wurde nicht weiter untersucht.

## Funktionalitaet / verbleibende Tests

Der Build bestaetigt Kompilierung, aber keine End-to-End-Funktion. Ohne autorisierten App-Start bleiben offen:

- Empfaenger startet beim Wechsel auf „Empfangen“; IP, Code, Fingerabdruck und Kopieren testen.
- Zwischenablage: Code aus kopierten Daten einfuegen.
- Connect/Disconnect, TLS-Zertifikatsvergleich und Empfangsgenehmigung testen.
- Bildschirmfreigabe und Live-Vorschau testen.
- Windows-/Fusion-Gesten, Ziehen halten, direkte Touchsteuerung in der Vorschau testen.
- Touchbedienung aller Buttons, Slider, Checkboxen und des Bedienfeld-Expanders testen.
- Windows-Shortcuts, Medien-/Helligkeitstasten, Launcher, PC-Aktionen und Text senden testen.
- Testen auf kleinen Displayabmessungen und im Fenster-/Vollbildbetrieb.
- Release-Build wurde ausgefuehrt und ist erfolgreich. Ein Publish-/Signatur-Build wurde nicht ausgefuehrt.
- Es wurden keine automatisierten Unit- oder UI-Tests erstellt oder ausgefuehrt.

## Hinweise / Risiken

- Es gibt keine dedizierten Tests. Nach Code- oder XAML-Aenderungen den Debug-Build wiederholen.
- Die Eingabe von Verbindungscode aus Clipboard akzeptiert genau einen sechsstelligen Zahlenblock; mehrere passende Codes werden bewusst abgelehnt.
- Der gespeicherte Zielwert ist nur die letzte IPv4-Adresse, kein Verbindungscode oder Geheimnis.
- Der Empfaenger ist weiterhin opt-in, wird aber nun beim Moduswechsel automatisch gestartet; Verfuegbarkeit des Netzwerkports und Windows-Firewall muessen zur Laufzeit geprueft werden.
- `MainWindow.xaml`/`MainWindowSurface.xaml`/`MainWindowView.xaml` nicht als Source of Truth ansehen; aktuelle Ansicht ist `MainWindowPremium.xaml`.
