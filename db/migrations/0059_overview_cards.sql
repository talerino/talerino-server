-- The overview is made of cards (docs/frontend.md): which ones a person wants, in their order. null: the usual ones.
-- user_preferences already has row-level security (own row only) and grants (0007).
alter table app.user_preferences add column overview_cards text[]
  check (overview_cards is null or (cardinality(overview_cards) <= 30 and array_position(overview_cards, null) is null and octet_length(overview_cards::text) <= 1000));
