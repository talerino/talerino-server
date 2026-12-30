# Documents
Summary: Files kept with what they are about: contracts, invoices, warranties. Row-level security decides who sees one; the files are encrypted outside the database, each with its own key.
Code: db/migrations/0020_documents.sql, 0024_documents_more.sql, 0031_project_flow.sql, src/Ctrack.Core/FileVault.cs, src/Ctrack.Api/DocumentEndpoints.cs, src/Ctrack.Admin/Pages/Files.cshtml, web/src/documents.tsx, 0056_document_reading.sql, src/Ctrack.Api/DocumentReading.cs, web/src/pages/Documents.tsx, PageEditor.tsx, web/src/Preview.tsx, pdf.ts, Markdown.tsx
Related: receipt-agent.md, security-privacy.md, sharing.md, backups.md, operations.md
Last updated: 2026-12-31

Designs: superpowers/specs/2026-12-22-file-storage-design.md and 2026-12-22-communities-and-documents-design.md (section 5).

## Switching it on

Two things must be true before anyone can add a file; the app says which one is missing.

1. **The server has a key**: `CTRACK_FILES_KEY` in `/opt/ctrack/.env`, 32 random bytes in base64. New servers get one from the first-boot script, older ones from their next release (`deploy/ensure-settings.sh`). It is in every backup too, as `files.key.age`, readable only with the recovery key. Never change it once files are stored: without it nobody can open the documents. If it is missing although documents are stored, a release stops and says so instead of making a new one.
2. **A backup of the server has included the files**: any successful one made since this version, even while there were no files yet (`system_backups.with_files`). Or an admin accepts the risk under Documents in the console.

## How it works

- `documents`: title, type, other party, note, tags, valid from and until, days of notice. Homes and sharing like every shared record (sharing.md).
  Tags are free words; the app suggests the ones in use and keeps their spelling (web/src/TagInput.tsx), so there is no table of them.
- `document_versions`: one row per stored file, never changed. A new file is a new version; older ones stay readable.
- `document_links`: attaches a document to accounts, entries, planned costs, assets, projects, and lines and offers of a project (0031). A link is visible only to someone who may see both sides; for an entry that means its details, for a line or an offer the project. What the document is about can be deleted; the document stays.
- **Bin**: deleting moves a document to the bin, visible only to its owner (or the community's owner and admins). After 30 days it is deleted.
- **Dates**: Expiring sorts by the day something has to be done (end minus notice). The Overview tells 30 days ahead.
- **Limits**: 25 MB per file and 2 GB per person, set in the console. They count for the document's owner, or for the community that owns it (each has the same space), with older versions, the bin and the words found inside files. One upload at a time per person, and none when the disk would have less than 1 GB free (`Files:KeepFreeMegabytes`).
- Types are recognised by the first bytes, not by the name: PDF, pictures, Office files, text, ZIP. PDF, pictures, text and pages are shown in the app; everything else is a download. Nothing in a file runs in the app.

## Storing

- An upload is the request's whole body, with the name in a header, so it is encrypted while it arrives and never lies readable in a temporary file. Names never appear in addresses.
- `FileVault` encrypts in chunks of 64 KiB with AES-256-GCM. A chunk's number, whether it is the last, and the file's storage key are authenticated, so a file that was changed, shortened or exchanged is refused.
- Each file's own key is in the database, wrapped with the server's key. The disk alone, or the database alone, gives nothing away. Whoever controls the running server can read files; only end-to-end encryption would change that (#19).
- `IFileStore` is the only thing that knows where files lie. Today that is `DiskFileStore` on the volume `files`. S3-compatible or blob storage would be another implementation, with its name in `document_versions.store`.
- Order: file first, then the row. `FileTidying` (in the API, daily) deletes files without a row that are older than a day, but none while a backup is being made, and logs how many documents have no file or were stored with another key.

## Showing files

The panel shows the beginning, Open shows it all over the page. PDFs are drawn by pdf.js as pictures: scripts, forms and links in them do nothing. Its decoders, fonts and character maps come from this server (`/pdfjs/`, copied by a plugin in `vite.config.ts`). Only pages near the screen are drawn, so long files don't fill a phone's memory. The server never takes a file apart.

## Searching inside files

- Searching also finds words in the newest version of PDFs with text, of text files and of pages, without minding capitals and marks (`ciscenje` finds `čiščenje`). A scanned paper is a picture: its words are found only when the owner's agent has read it (next section).
- The **browser** takes the text out of a PDF, right after adding it. For PDFs stored otherwise it happens while someone who may change them has Documents open. When the viewer can't be loaded, nothing is stored and it is tried again another time. It is stored once per version (`app.set_version_text`), up to 500 000 characters.
- The text is as private as the file: compressed and encrypted with a key made from the file's own (`text_sealed`), so the database can't search it. The API opens the texts the person may see, one by one, for every search. That is fine for some thousands of documents. One search looks at the newest first and stops after 5 seconds or 50 million characters; the page then says that not every file was looked into (header `X-Search-Incomplete`). The search words travel in the request's body, never in the address.

## Read by one's own agent

Off until a person chooses one of their **own** agents under Settings › Agent - OCR (`app.set_document_agent`), for new documents only or for all. The agent reads the words of scans and photos, for the search, and proposes title, type, other party, dates and tags.

- **Which files** (`app.document_queue`): the newest version of documents the person owns, PDF, JPEG or PNG, not from the bin. Not what a community owns, not what others share, and not kept receipts, which were read as receipts. A new version is read again.
- **Whose agent:** only one the person owns, never one that is shared with them, and never the server's reader. The database checks it at the choice, when a file is handed out, when it is fetched and when the result comes. Switching off, revoking the agent or deleting the document ends all of that at once, also for a file it holds.
- **What the agent is told:** the file and its type, the tags and types the person uses (so that it proposes the same ones), and the language of their app. Never the document's name, fields or links.
- `document_readings`: one row per version, with the state (waiting, reading, read, failed). A file is lent for an hour; after three interrupted tries it counts as failed. *Read again* starts anew. One result is taken for each reading, checked and saved in one step. A result after the hour still counts if nobody else has the file by then: it is the same person's agent, and a version never changes.
- **Words** go into `text_sealed` like those the browser finds, but only if there are none, or more than twice as many: the browser reads all pages of a PDF with text, the agent only the first five.
- **Proposals** are encrypted like the text (`suggested`). Only what is worth asking about is kept: fields that are empty, a title that is still the file's name, tags the document hasn't got, in the person's own spelling. Values that the form would refuse are thrown away.
- **Nothing changes by itself.** The panel shows the proposals above the form; *Accept* puts one into the form, *Save* stores it. Saving, with or without them, or *Dismiss* settles them (`settled_at`). Only the owner sees them, also when the document is shared.

## Pages

Written in Talerino in Markdown and stored as a document `Title.md`, with sharing, links, bin and versions like any other. Every save is a version. A save names the version it was based on (`X-Base-Version`); if there is a newer one, it is refused and the person decides. HTML in a page is shown as text, and pictures from other servers become links, because loading them would tell that server who reads the page.

## Receipts

The photo of a receipt can be kept when it goes to the ledger, or from the scan as long as the photo exists (30 days). Settings > Defaults has the choice for all. It becomes a private document of its owner, attached to the entry, with `source = 'receipt'`. Those have a list of their own (Documents > Receipts); the main list leaves them out and only says when a search matches one. With an end date, like a warranty, they appear under Expiring too.

## Not built yet

Other stores than the disk, moving files between stores.
