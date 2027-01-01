# Demo server
Summary: A server that shows Talerino to visitors. One click makes an account with sample data for each of them; it is deleted after a set time. How to run one, what visitors can't do, and the sample data.
Code: src/Ctrack.Api/DemoEndpoints.cs, src/Ctrack.Api/Data/sample.sql, sample-second.sql, web/scripts/demo-load.mjs, db/migrations/0051_demo.sql, 0054_demo_household.sql, web/scripts/pictures.mjs, web/src/pages/Login.tsx, web/src/Shell.tsx
Related: easy-install.md, security-privacy.md, auth.md
Last updated: 2027-01-02

## Running one

Use a server of its own: never the one with your finances. Install Talerino as in easy-install.md, but don't open the link it prints, because an account that isn't a visitor's switches the demo off. Then put `CTRACK_DEMO_MINUTES=120` into `.env` (5 to 1440) and run `docker compose up -d`. The sign-in page now shows only *Open the demo*.

The API and the database both guard this: `app.demo_start` refuses as soon as anybody else has an account on the server, and `app.demo_clear` only finds accounts that `demo_start` made. Without the setting, `/auth/demo` doesn't exist.

Before it is public:

- Set `CTRACK_CONTACT` and `CTRACK_PRIVACY_URL` in `.env`; both are linked on the sign-in page and above every page of the demo. The notice must cover what the server does see: internet addresses, a cookie that keeps the visitor signed in, and what they type until it is deleted.
- Leave `BACKUP_AGE_RECIPIENT` empty, so that nothing a visitor types outlives the demo in a backup.
- The release workflow only updates the maintainer's own server. Update the demo as easy-install.md says, soon after each release.
- Search engines are told to stay away (`robots` in `web/index.html`, on every server).

## How many visitors

Measured with `web/scripts/demo-load.mjs`, the API and the database together on one processor core: 30 visitors who arrive within 20 seconds and then look around get their household in about half a second and pages in about 50 ms (95 % within 130 ms). Of 100 who arrive within 20 seconds, about half are told to try again later, and pages stay under half a second for the others. The two processes took up to about 660 MB together, so take a server with 2 GB.

Two households are filled at a time; the others wait up to 20 seconds for their turn (`DemoEndpoints`). Run the script again after a change to the sample data or to how rights are checked.

## Why one account for each visitor

A shared account that is reset every two hours would show everybody what the last person typed, and throw people out in the middle. So each visitor has an account of their own, and its time counts from their first click. Row-level security keeps visitors apart as it does people on any other server.

Once a minute the API deletes accounts whose time is over, with `app.delete_my_account` as if the person had done it. At most 300 exist at a time, and one network address can start 20 an hour. A page that is open when the time is over offers a new demo.

## What visitors can't do

`DemoMiddleware` refuses what others could get to see or what costs something: uploading files and receipts (the sample receipt can be corrected and added to the ledger), inviting people, connecting agents, backups, plugins, calendar addresses, notifications, importing files (somebody would take a real bank statement), and everything about signing in. Unknown barcodes are not looked up outside. A request can hold 64 KB, and a visitor can make 1000 changes, so that nobody fills the disk. A new function of that kind belongs in its list; `DemoTests` holds examples.

## Sample data

`SampleData` (DemoEndpoints.cs) fills the household, always as one of its two people, so the database checks it like anybody's input:

- `Data/sample.sql`, as the visitor: two years and the current month of accounts, a loan, a card, categories, assets, food, purchase lists, a project with offers, planned costs and a forecast. Most of it is shared with the community *Our home*.
- Two receipts: one in the ledger, one that was read and waits for the visitor.
- `Data/sample-second.sql`, as **Marco**, the second person: his share, his purchases, lines on the purchase list, and one entry with *Amount only*, which the visitor sees as a private entry.
- Four documents, one of them not shared. They and the receipts are PDFs that `SamplePdf` writes. Without `CTRACK_FILES_KEY` the documents are left out.

`app.demo_companion` makes Marco once for each visitor. He has no session and no way to sign in, and `demo_clear` deletes him together with the visitor; he doesn't count towards the 300.

`{{English}}` becomes the language of the page (`Texts.Fill`; the translations are in `src/Ctrack.Api/Languages/`). Dates count from today, and the amounts are the same each time, so pictures and videos can be made again. Names of shops are general words, never real ones. The roles on a real server may not make temporary tables; the test database has the same rights, so a script that needs more fails there.

## Pictures for the documentation

`node scripts/pictures.mjs <address of a demo server>` in `web/` makes every picture in `docs/images` again. Run it after a change that shows in them.
