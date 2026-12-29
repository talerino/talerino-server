-- Purchases on a credit card that are paid in instalments: one entry for each instalment, dated ahead (docs/data-model.md, Instalments).

-- Whether the card offers it, and what the bank charges for each instalment.
alter table app.accounts
  add column instalments boolean not null default false,
  add column instalment_fee_minor bigint not null default 0,
  add constraint accounts_instalments check (not instalments or type = 'credit'),
  add constraint accounts_instalment_fee_minor_limit check (instalment_fee_minor between 0 and 100000000000000);

-- Which purchase an entry is a part of. Among the details, because it says something about the purchase: whoever may see the amount only
-- doesn't learn it. The purchase goes by the id of its first instalment.
alter table app.entry_details
  add column instalment_plan uuid,
  add column instalment_no smallint,
  add column instalment_of smallint,
  add constraint entry_details_instalment check (
    (instalment_plan is null and instalment_no is null and instalment_of is null)
    or (instalment_plan is not null and instalment_no is not null and instalment_of is not null and instalment_of between 2 and 60 and instalment_no between 1 and instalment_of));
create unique index entry_details_instalments on app.entry_details (instalment_plan, instalment_no) where instalment_plan is not null;
