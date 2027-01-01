# Frontend
Summary: React single-page app in `web/` (Vite, TypeScript, TanStack Query), built to static files that the API gives out. Covers the overview, ledger, accounts and sharing, assets, consumables, shopping list, receipt scanning, communities, and settings (lists, agents for receipts and backups).
Code: web/
Related: design.md, auth.md, security-privacy.md, testing.md, decisions/0009-frontend-react.md
Last updated: 2027-01-02

## Running it

```
cd web
npm ci
npm run dev          # http://localhost:5173, proxies /api, /auth, /health to CTRACK_API (default http://localhost:5080)
npm run build        # type-check + static build in web/dist
npm run e2e          # Playwright against `vite preview` and a running API (see testing.md)
```
For local work without Google or Entra, run the API with `ASPNETCORE_ENVIRONMENT=Development` and `Auth__DevSignIn=true`: the sign-in page then offers "Development sign-in" by email (`GET /auth/dev`). It is refused unless both are set, so it can never be on in production.

## Structure

- `src/api.ts`: `api.get/post/put/del` (same-origin, CSRF header on writes, `ApiError` with the server's message) and the response types.
- `src/App.tsx` asks `/api/me` whenever the tab is looked at. Not reachable: a banner, and the page stays. Signed out: the page is hidden, not removed, and signing in happens in another tab, so what was typed is kept; when somebody else signs in, the tab starts anew. `src/Boundary.tsx`: a hint with Reload instead of a white page.
- `src/format.ts`: money from minor units, dates, relative times. `src/ui.tsx`: shared pieces (`Section`, `Field`, `Money`, `useAction` = mutation plus cache invalidation, `ShareSelect`).
- `src/Shell.tsx`: the frame. The `modules` table in `src/places.ts` defines the left menu and each module's sections in the top menu. Phones have a bar at the bottom with four places of the person's choice (`places`, Settings > UI customization, `user_preferences.phone_bar`) around the + button; modules that no place leads to are in the account menu there. The + opens a small menu (Scan receipt or bill, New entry); add a page to it and to the routes in `App.tsx`. The account menu (initials, top right) holds only what concerns the person; how the app behaves goes under Settings.
- Signing in: `src/pages/Login.tsx`, `src/pages/Welcome.tsx` (links from invitations, outside the app's frame), `src/ProfileSignIn.tsx`, with the calls and texts in `src/signIn.ts` and shared fields in `src/signInParts.tsx`. Passwords go through `asTyped`. While recovery codes are shown the app must not go on by itself (`onHold`).
- `src/icons.tsx`: the logo (same drawing as `public/favicon.svg` and the admin layout) and the icon set (24 px grid, 1.75 px lines).
- `src/AccountPicker.tsx`: one, several or all accounts (the ledger's `?account=` holds an id, ids with commas, or `all`). `src/popup.ts`: menus that close by themselves.
- `src/scans.ts`: sending receipt photos, one after another. `src/bill.ts`: finds and reads a payment slip's QR code on the device (zxing-cpp as WebAssembly, loaded on first use, served from this server). `src/planned.ts`: due dates and totals.
- `src/Suggestions.tsx` with `src/suggestionLists.ts`: ready-made list entries, one file per language in `src/suggestions/`, loaded when the form opens.
- `src/pages/Scan.tsx`: the live camera (`/scan`, whole screen): `src/paper.ts` finds the sheet several times a second on a small copy, the photo is taken when it lies still, cut out with a margin and sent as JPEG; a payment slip's QR code opens the bill at once. Straightening stays with the receipt agent.
- Installable app: `public/manifest.webmanifest`, icons drawn from `favicon.svg`, and `public/sw.js`, which only takes files shared from other apps (`src/shared.ts` picks them up and empties the shelf). The service worker must never cache pages or API answers.
- `src/Choose.tsx`: a drop-down written like a `<select>`; with more than eight options it becomes searchable. Use it for lists that grow. `src/Picker.tsx`: several of a few things (accounts, what the calendar shows). `src/FreeInput.tsx`: free text with suggestions; `src/ContactInput.tsx` is that for contacts.
- Deleting the record whose page is open goes through `useRemoval` (`ui.tsx`), which refreshes the list and not the page that is gone.
- `src/CurrencySelect.tsx`: the server's currency list. `src/CommunityCards.tsx`: the community tiles.
- `src/sortable.ts`: rearranging rows by a handle, with mouse, finger or arrow keys.
- Words in the app: *contact* is what the code and the API call a payee (whoever money goes to or comes from), *merchant* is the contact on a receipt, *purchase list* is the code's shopping list.
- Totals in the overview are in the user's default currency; others are listed apart until there are exchange rates.
- Defaults have two levels, system (admin console) and user: `useDefaults()` in `src/ui.tsx`; `App.tsx` loads them before the first page and passes the formats to `src/format.ts`. New forms start from them; editing never does.
- `src/home.ts`: whose a record is ("Belongs to"); create and save through `createIn`/`saveIn`, which also hand over. `ShareSelect`, `GiveTo` and `useHomeName` in `ui.tsx` show it.
- `src/overview.tsx`: the cards of the overview, one list with an id, a name and a component each. Which ones a person wants, in their order, is `user_preferences.overview_cards` (null: `usualCards`; a new card doesn't push itself in there for others). A card one has chosen says when it is empty; among the usual ones it stays away. Notices that something needs attention stand above the cards and can't be removed.
- `src/charts.tsx`: `Columns` and `Lines`, drawn as SVG in the width there is. `Lines` is hidden from screen readers, so its page adds a table (`.unseen`).
- `src/budget.tsx`: how a project's budget stands, on its page and its card.
- `src/pages/`: one file per page: Dashboard (overview: notices, cards, choosing them), Ledger, Accounts (sharing), Inventory (assets), Consumables, Shopping, Receipts (upload, review, apply, match lines), Communities (the list), CommunityPage (one community), Planned (what is due, paying, reviewing payment slips), Lists (everything users can choose from: add, edit, archive), Agents (Agent - OCR), Backups (Agent - Backup), Profile.
- Data is fetched with TanStack Query keys named after the resource (`["accounts"]`, `["stock"]`…); writes invalidate the keys they affect. Pages that wait for background work (scans, agents) poll only while something is pending.

## Languages

- The code is in English and marks every text: `t("Save")`, `t("{0} of {1}", a, b)`, and `tx(...)` where a value is an element, such as a link (`src/t.ts`). The English text is the key. `{app}` is the name of the app.
- Every other language is one file, `src/lang/<code>.json`. A text that depends on a number has a form for each case the language knows (`one`, `two`, `few`, `other`; `on` says which value counts). Write whole sentences, never pieces put together: other languages order and bend words differently. `"Bin#throw away"`: what follows `#` tells two meanings of one English word apart.
- **Wording: professional, and clear to someone who knows no accounting.** It applies to every language, to the web app, the admin console, plugins (`plugin.json` and what they answer) and the programs for computers:
  - Short, neutral, complete statements. Say what is the case and what to do next: "The provider is currently unavailable. Try again shortly."
  - The usual term, the same one everywhere: record, delete, disconnect, server administrator, community, cost centre. "Turn on" and "Turn off" for functions, "Select" for a choice, "Enter" for typing.
  - No short forms (cannot, not can't), no remarks, no jokes, no "by itself", "somebody", "whoever", "for good". Automatically, a person, permanently.
  - Labels are nouns or a verb with its object ("Purpose", "Create code"), never questions. A question is only for a confirmation, and it names the consequence: "Delete {0}? This action cannot be undone."
  - An empty list: "No projects yet. Add your first project, e.g. a renovation."
  - Slovenian: formal "vi", "skrbnik strežnika", "samodejno", "Vnesite", "Izberite", "Dejanja ni mogoče razveljaviti." Receipt is "blagajniški račun" wherever "račun" could be an account.
  - `scripts/texts.mjs` refuses the most common slips in the English texts.
- Messages from the server stay English and are looked up in the same file (`told`); `src/lang/server.json` lists those that are translated. Stored words such as `owner` or `checking` go through `word` (`src/words.ts`).
- **No text that a person sees stands in the code in two languages.** What the server itself says (notifications, the calendar for phones, the household of the demo) goes through `Texts.Say(language, "English text")` (`src/Ctrack.Api/Texts.cs`), with the same kind of files in `src/Ctrack.Api/Languages/`. What a plugin is called stands in its `plugin.json`; what it answers, in its own repository. Emails and the admin console are English.
- `node scripts/texts.mjs` runs with every build. It fails when Slovenian lacks a text, and for every language when a text is unused or has other values than the English one. What another language lacks is shown in English and only mentioned, so that a change need not wait for all translations. `TextsTests` does the same for the server.
- Names end in "(beta)" in `src/lang/names.json` until somebody who speaks the language from birth has read it all.
- The language is chosen before the app is loaded (`src/languages.ts`), because some texts are read once: another language takes a fresh page. What counts: the server's, when the admin allows only that one; else the person's own (Settings > Defaults); else the server's default. Before signing in: `GET /auth/look` and what this browser showed last.
- A new language:
  1. `src/lang/<code>.json` and its name in `src/lang/names.json`, from which the admin console has it too;
  2. `src/suggestions/<code>.json`, `src/Ctrack.Api/Languages/<code>.json` and its texts in `plugins/*/plugin.json` (`TextsTests` says what is missing);
  3. the guide in `src/guide/<code>/`, with an `index.ts` like the others; a chapter that is missing is shown in English;
  4. its format of dates and amounts in `src/pages/Defaults.tsx` and `Settings.cshtml.cs`, if it isn't there, and its English name in `DocumentModel.cs`, for the agent that reads documents.
  A language that is written from right to left needs more than that: the layout isn't ready for it.

## Deploying

The built app is part of the server's image, and the API gives it out: files as they are, `index.html` for every other address of the app (`src/Ctrack.Api/WebPages.cs`, deployment.md).

## Rules for UI code

- Same-origin calls only, `credentials: 'same-origin'`; send `X-Ctrack-Csrf: 1` on POST/PUT/PATCH/DELETE (`api.ts` does both).
- Money is integer minor units from the API; format with `money()` and the account currency; parse input with `parseMoney()` (accepts `12,34`, `12.34`, `1.234,56`, `1,234.56`; null for what it can't read and for `1.234`, which can mean two things). Never treat null as zero or empty: show `amountProblem()`.
- An entry with `details: null` is "amount only": show "Private entry" and the amount.
- Content Security Policy (`web/csp.txt`, sent by the server and by `vite preview` and checked by the e2e tests): same-origin scripts and styles only, no inline `<script>` or `<style>`, no CDNs; WebAssembly is allowed for the QR reader (`wasm-unsafe-eval`, which does not allow `eval`); fonts are bundled (`@fontsource`). React's `style={{…}}` is fine (set through the DOM, not inline markup).
- How it looks and what a page is made of: design.md. Every input has a label, which the tests find it by.
- Never put notes, payees or amounts in URLs or in anything logged.

## User guide

- `web/src/guide/<language>/<chapter>.md`, one text for the app (`/help`) and the website (repository talerino/website, which takes the texts from here). `chapters.json` has the order, the pages each chapter belongs to (the question mark at the top opens it) and its address on the website.
- `scripts/guide.mjs` runs with every build: every name in bold must be one that the app shows in that language, every language has the same parts, and every page of the menu has a chapter. English and Slovenian must be right; for the others it only says what is different. So a button that gets another name stops the build until the guide says it too.
- What a chapter is: what the page is for in a sentence, then the few things one does there. No list of all fields. `{app}` is the name of the app.
- **A change that somebody would notice changes the guide in the same pull request.**
