# Collegare una banca

Con il plugin bancario i pagamenti vengono registrati automaticamente nel registro. Il plugin è facoltativo e l'amministratore del server deve prima renderlo disponibile.

## Prima di iniziare

- Il collegamento passa da Enable Banking, un servizio autorizzato finlandese. È necessario un account gratuito presso di loro.
- {app} ha accesso in sola lettura. Non può effettuare pagamenti o trasferimenti.
- Senza collegamento è possibile importare un estratto conto in qualsiasi momento: **Esportazione / Importazione** nel registro.

## Dove viene conservata la chiave

Si sceglie nel primo passaggio:

- **Sul mio computer**: la chiave non lascia mai il computer. I pagamenti vengono recuperati mentre il computer è acceso.
- **Sul server**: non è richiesta alcuna installazione e i pagamenti vengono recuperati in qualsiasi momento. La chiave è conservata cifrata.

## Configurazione

1. In **Impostazioni** e **Plugin** attivare il plugin bancario e concedere le autorizzazioni richieste.
2. Seguire i passaggi nella sua pagina: creare una chiave, inserire il certificato presso Enable Banking, scegliere la banca e approvare lì l'accesso.
3. Scegliere quale conto di {app} corrisponde a quale conto bancario.

## Pagamenti da controllare

I pagamenti già registrati o scansionati vengono riconosciuti da data e importo. Se {app} non è certa, elenca il pagamento in **Pagamenti da controllare** in attesa di una decisione.

## Dopo alcuni mesi

Di tanto in tanto le banche richiedono una nuova approvazione, spesso dopo 90 o 180 giorni. La pagina avvisa per tempo e porta direttamente alla banca.
