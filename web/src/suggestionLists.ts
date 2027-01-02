import { useQuery } from "@tanstack/react-query";

/** Ready-made list entries, so nobody starts from an empty list. One file per language in suggestions/, loaded when it is needed. */
export interface Suggestion { name: string; group: string; income?: boolean; food?: boolean }
export type SuggestionList = "categories" | "items" | "locationTypes";

type Groups = Record<string, string>;
const files = import.meta.glob<{ default: Record<"categories" | "income" | "food" | "supplies" | "locationTypes", Groups> }>("./suggestions/??.json");
/** The languages there are suggestions in. */
export const suggested = Object.keys(files).map((f) => f.slice(-7, -5));

const list = (groups: Groups, extra: Partial<Suggestion> = {}): Suggestion[] =>
  Object.entries(groups).flatMap(([group, names]) => names.split(", ").map((name) => ({ name, group, ...extra })));

export const useSuggestions = (language: string, what: SuggestionList) => useQuery({
  queryKey: ["suggestions", language, what], staleTime: Infinity,
  queryFn: async () => {
    const all = (await files[`./suggestions/${language}.json`]()).default;
    return what === "categories" ? [...list(all.categories), ...list(all.income, { income: true })]
      : what === "items" ? [...list(all.food, { food: true }), ...list(all.supplies, { food: false })] : list(all.locationTypes);
  },
});
