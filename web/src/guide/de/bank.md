# Bank verbinden

Mit dem Bank-Plugin werden Zahlungen automatisch im Kontobuch erfasst. Das Plugin ist optional, und der Serveradministrator muss es zuerst bereitstellen.

## Bevor Sie beginnen

- Die Verbindung läuft über Enable Banking, einen zugelassenen Dienst aus Finnland. Sie benötigen dort ein kostenloses Benutzerkonto.
- {app} hat nur Lesezugriff. Zahlungen oder Überweisungen sind nicht möglich.
- Auch ohne Verbindung können Sie jederzeit einen Kontoauszug importieren: **Export / Import** im Kontobuch.

## Wo Ihr Schlüssel aufbewahrt wird

Das legen Sie im ersten Schritt fest:

- **Auf meinem Computer**: Der Schlüssel verlässt Ihren Computer nie. Zahlungen werden abgerufen, solange der Computer eingeschaltet ist.
- **Auf dem Server**: Keine Installation erforderlich, und Zahlungen werden jederzeit abgerufen. Der Schlüssel wird verschlüsselt gespeichert.

## Einrichten

1. Schalten Sie unter **Einstellungen** und **Plugins** das Bank-Plugin ein und erteilen Sie die angeforderten Berechtigungen.
2. Folgen Sie den Schritten auf seiner Seite: Erstellen Sie einen Schlüssel, geben Sie das Zertifikat bei Enable Banking ein, wählen Sie Ihre Bank und genehmigen Sie dort den Zugriff.
3. Legen Sie fest, welches Konto in {app} zu welchem Bankkonto gehört.

## Zu prüfende Zahlungen

Zahlungen, die Sie bereits erfasst oder gescannt haben, werden an Datum und Betrag erkannt. Ist {app} nicht sicher, steht die Zahlung unter **Zu prüfende Zahlungen**, damit Sie entscheiden.

## Nach einigen Monaten

Banken verlangen von Zeit zu Zeit eine neue Genehmigung, oft nach 90 oder 180 Tagen. Die Seite informiert Sie rechtzeitig und führt Sie direkt zu Ihrer Bank.
