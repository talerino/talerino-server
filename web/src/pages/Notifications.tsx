import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { api } from "../api";
import { dateTime } from "../format";
import { PageHead } from "../panel";
import { canNotify, here, isApple, isBlocked, turnOff, turnOn, type Kind, type Notify } from "../notify";
import { ErrorText, Loading, useAction } from "../ui";
import { t } from "../t";

const kinds: [Kind, string, string][] = [
  ["events", t("Events"), t("Before an event starts, as set in its reminder, and on its day.")],
  ["payments", t("Payments"), t("On the due date, and one and seven days after it if the payment is still open.")],
  ["documents", t("Documents"), t("30 days and 7 days before a document ends or a notice period expires, and on the day.")],
  ["warranties", t("Warranties"), t("30 days before a warranty ends.")],
  ["food", t("Food"), t("Two days before the best-before date and on the day.")],
];
const keys = [["notifications"], ["notifications-here"]];

/** Which messages one gets, when, and on which devices. */
export function Notifications() {
  const state = useQuery({ queryKey: ["notifications"], queryFn: () => api.get<Notify>("/api/notifications") });
  const mine = useQuery({ queryKey: ["notifications-here"], queryFn: here });
  return (
    <main className="page">
      <PageHead title={t("Notifications")} />
      <ErrorText error={state.error} />
      {state.data && !mine.isLoading ? <Settings state={state.data} mark={mine.data ?? null} /> : !state.error && <Loading />}
    </main>
  );
}

function Settings({ state, mark }: { state: Notify; mark: string | null }) {
  const qc = useQueryClient();
  const device = state.devices.find((d) => d.mark === mark);
  const [blocked, setBlocked] = useState(isBlocked);
  const { settings } = state;
  const on = useAction(() => turnOn(state.key), keys);
  const off = useAction(turnOff, keys);
  const test = useAction((id: string) => api.post(`/api/notifications/devices/${id}/test`), keys);
  const remove = useAction((id: string) => api.del(`/api/notifications/devices/${id}`), keys);
  const save = useAction((b: Notify["settings"]) => api.put("/api/notifications/settings", b), [["notifications"]]);
  // Seen at once; what the server says comes after.
  const set = (part: Partial<Notify["settings"]>) => {
    const next = { ...settings, ...part };
    qc.setQueryData<Notify>(["notifications"], (s) => s && { ...s, settings: next });
    save.mutate(next);
  };

  return (
    <div className="settings">
      <div className="setting">
        <div><b>{t("This device")}</b><div className="muted small">
          {device ? t("Notifications are turned on. They also arrive when {app} is closed.")
            : !canNotify() ? isApple() ? t("On an iPhone or iPad, first add {app} to the home screen: select Share, then Add to Home Screen. Then open it from there.") : t("This browser does not support notifications, or the page was not opened over a secure connection (https).")
            : blocked ? t("Notifications from this page are blocked in the browser. Allow them in the browser's settings for this page, then reload the page.")
            : t("Receive a message on this device when something is due. Turn it on separately on every phone and computer.")}
        </div></div>
        <div className="row">
          {device ? <>
            <button type="button" disabled={test.isPending} onClick={() => test.mutate(device.id)}>{t("Send a test message")}</button>
            <button type="button" disabled={off.isPending} onClick={() => off.mutate(undefined)}>{t("Turn off")}</button>
          </> : canNotify() && !blocked && <button type="button" className="primary" disabled={on.isPending} onClick={() => on.mutate(undefined, { onSuccess: () => setBlocked(isBlocked()) })}>{t("Turn on")}</button>}
        </div>
      </div>
      {test.isSuccess && <p className="pos" role="status">{t("The message has been sent. If it does not appear, check the notification settings of the device.")}</p>}
      <ErrorText error={on.error ?? off.error ?? test.error} />

      <div className="setting">
        <div><b>{t("Notify me about")}</b><div className="muted small">{t("Records shared with you are included. Everyone chooses this for themselves.")}</div></div>
        <fieldset className="checks places">
          <legend className="unseen">{t("Notify me about")}</legend>
          {kinds.map(([id, name, text]) => (
            <label key={id} className="check"><input type="checkbox" checked={settings.kinds.includes(id)} onChange={(e) => set({ kinds: e.target.checked ? [...settings.kinds, id] : settings.kinds.filter((k) => k !== id) })} />
              <span className="stack">{name}<span className="muted small">{text}</span></span></label>
          ))}
        </fieldset>
      </div>
      <div className="setting">
        <div><label htmlFor="n-morning"><b>{t("Time of the daily summary")}</b></label><div className="muted small">{t("Everything without a time of day comes in one message. On days without anything due, there is none.")}</div></div>
        <div><input id="n-morning" type="time" defaultValue={settings.morning} onBlur={(e) => e.target.value && e.target.value !== settings.morning && set({ morning: e.target.value })} /></div>
      </div>
      <div className="setting">
        <div><b>{t("Content of messages")}</b><div className="muted small">{t("Without details, a message only shows how many items there are, e.g. \"Payments due today: 3\". Messages can be read on a locked screen.")}</div></div>
        <div><label className="check"><input type="checkbox" checked={settings.details} onChange={(e) => set({ details: e.target.checked })} />{t("Show names and amounts")}</label></div>
      </div>
      <ErrorText error={save.error} />

      {state.devices.some((d) => d !== device) && <div className="setting">
        <div><b>{t("Other devices")}</b><div className="muted small">{t("Remove a device that you no longer use.")}</div></div>
        <div className="list">
          {state.devices.filter((d) => d !== device).map((d) => (
            <div key={d.id}><span>{d.name}<br /><span className="muted small">{t("Turned on {0}", dateTime(d.createdAt))}</span></span>
              <button type="button" className="small" disabled={remove.isPending} aria-label={t("Remove {0}", d.name)} onClick={() => remove.mutate(d.id)}>{t("Remove")}</button></div>
          ))}
        </div>
      </div>}
      <ErrorText error={remove.error} />
    </div>
  );
}
