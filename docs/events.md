# Events
Summary: Appointments, birthdays, waste collection, services: when they are, what they are about and what they cost. Shown on their own page, in the calendar, on the overview and with the project or asset they belong to.
Code: db/migrations/0057_events.sql, src/Ctrack.Api/EventEndpoints.cs, web/src/events.tsx, web/src/pages/Events.tsx
Related: calendar.md, notifications.md, planned.md, sharing.md, security-privacy.md
Last updated: 2026-12-31

## When

- `events` has the first date, an optional time, an end, and a repetition (every so many days, weeks, months or years, optionally until a date). **No repetition is stored as a row**: `app.repeat_days` counts them from the first one, on its own day, so that the 31st doesn't creep to the 28th, and 29 February is the 28th in other years.
- Dates and times are those on the clock at home. There is no time zone.
- `event_marks`: one date is *done* (then the next one is what matters, and the event has a history) or *skipped* this once (then it is in no calendar). Everything else about the date comes from the event. To move one date, skip it and add an event of its own.
- `nextOn` is the first date that isn't over, done or skipped. Without one, the event is under *Past*.

- `remind_minutes`: how long before the start people are told (notifications.md); for a whole day, full days before its morning. It belongs to the event; whether one gets messages at all is each person's own choice.

## Whose

The rules of every shared record (sharing.md): private unless given a community; its members edit, viewers look; it can be handed to the community. `who` is free text: children and pets have no account.

## What it is about

- **Project and asset**: one each. Linking needs a record one can see. Somebody who sees the event but not the project gets no name, and editing doesn't lose the link. The project's and the asset's page list their events; an asset's service has its history there.
- **Documents**: `document_links.event_id`, visible to who may see both.

## What it costs

- **Expected cost**: a planned cost with `recurring_costs.event_id`, so that it is paid, repeated and forecast like any other (planned.md). Name, amount, repetition and owner follow the event. The due date is always a day on which the event takes place (`app.event_day`): never one that was left out, never after the last repetition, and on the event's own day of the month. It starts anew only when the event's dates are changed, because some may be paid. Leaving a date out means it needn't be paid; taking that back makes it due again. When the last one is settled nothing is due any more, until the event is made longer. A paid single cost is not planned again. Deleting the event deletes what is still planned.
- **Payments** (`event_entries`): whole entries, one event at most, so that nothing counts twice. Assigned by paying the planned cost, in the entry's form, or on the event. Only one's own. As with cost centres, everyone who sees the event sees date, amount and payer; shop and category only who may see that entry's details (`app.event_spending`). Totals are per currency; nothing is converted.
- An entry can be for an event, a project and a cost centre at the same time: three questions about the same money.

## Not built yet

Reading other calendars into Talerino, inviting people, events from scanned letters.
