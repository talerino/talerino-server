#!/usr/bin/env bash
# Every plugin runs as its plugin.json says and locked in: compares the stack file with the descriptions. Needs docker compose and python3.
# And start-stack.sh, with a stand-in for docker: running plugins get the new version and go on, the others stay stopped.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); t=$(mktemp -d); trap 'rm -r "${t:?}"' EXIT
fail() { echo "FAILED: $1" >&2; exit 1; }
sed 's/^\([A-Z_]*PASSWORD\|CTRACK_WORKER_CREDENTIAL_KEY\)=$/\1=ci-only/' "$here/.env.example" > "$t/.env"
docker compose --env-file "$t/.env" -f "$here/docker-compose.yml" --profile plugins config --format json > "$t/stack.json"
python3 - "$t/stack.json" "$here/../plugins" <<'P'
import glob, json, os, sys
stack = json.load(open(sys.argv[1])); services = stack["services"]; nets = {n: set(s.get("networks", {})) for n, s in services.items()}
plugins = {os.path.basename(os.path.dirname(f)): json.load(open(f)) for f in glob.glob(sys.argv[2] + "/*/plugin.json")}
assert plugins, "no plugins found"
assert {p["id"] for p in plugins.values()} == set(plugins), "a folder is called like its plugin"
on_server = {i for i, p in plugins.items() if "server" in p["runsOn"]}
assert {n[7:] for n in services if n.startswith("plugin-")} == on_server, "every plugin for the server is in the stack file, and no other"
for i in sorted(on_server):
    p, s, name = plugins[i], services["plugin-" + i], "plugin-" + i
    def must(ok, what): assert ok, f"{name}: {what}"
    must(s.get("profiles") == ["plugins"], "is started only from the console")
    must(s.get("read_only") is True and s.get("cap_drop") == ["ALL"] and "no-new-privileges:true" in s.get("security_opt", []), "is locked in")
    must(s.get("pids_limit") and s.get("mem_limit") and s.get("mem_limit") == s.get("memswap_limit"), "has limits and no swap")
    must(not s.get("ports") and not s.get("privileged") and not s.get("user") and not s.get("cap_add") and not s.get("devices") and s.get("network_mode") is None, "has no way in and no rights")
    must(not s.get("depends_on"), "waits for nothing of Talerino")
    inside, out = f"plug-{i}", f"plug-{i}-out"
    must(nets[name] == ({inside, out} if p["hosts"] else {inside}), "is on its own networks, with a way out only when it names whom it talks to")
    must(stack["networks"][inside].get("internal") is True, "its inner network has no way out")
    must({n for n, x in nets.items() if inside in x} == {name, "api", "worker"} and (not p["hosts"] or {n for n, x in nets.items() if out in x} == {name}), "only the API and the worker reach it")
    own = p.get("storage") is not None
    key = f"keys-plugin-{i}"
    must([v["source"] for v in s.get("volumes", [])] == ([key, name] if own else []) and not s.get("secrets"), "has a key and storage of its own exactly when its description says why")
    who = lambda source: sorted(n for n, x in services.items() if any(w.get("source") == source for w in x.get("volumes", [])))
    if own:
        must(all(v["type"] == "volume" for v in s["volumes"]) and s["volumes"][0].get("read_only") is True, "its storage is a volume, and it can't change its key")
        must(who(name) == [name], "nobody else has its storage")
        must(who(key) == sorted([name, "prepare"]), "nobody else has its key but the step that makes it")
    must(not any(w in k.upper() for k in s.get("environment", {}) for w in ("PASSWORD", "KEY", "SECRET", "TOKEN", "CONNECTION")), "has no secret in its settings")
# What "prepare" hands out: to each container its own volume, read only, and the one with everything to nobody.
who = lambda source: {n: v.get("read_only", False) for n, x in services.items() for v in x.get("volumes", []) if v.get("source") == source}
assert who("keys") == {"prepare": False}, "only prepare has all keys"
for part in ("postgres", "migrator", "api", "worker", "backup", "admin"): assert who("keys-" + part) == {"prepare": False, part: True}, f"keys-{part}"
assert who("web-settings") == {"prepare": False, "caddy": True}, "web-settings"
first = services["prepare"]
assert first.get("network_mode") == "none" and first.get("cap_drop") == ["ALL"] and first.get("cap_add") == ["DAC_READ_SEARCH"] and not first.get("ports"), "prepare is alone"
assert who("pgdata") == {"prepare": True, "postgres": False}, "pgdata"
print("ok:", ", ".join(sorted(on_server)))
P

mkdir "$t/bin" "$t/stack"; cp "$here/start-stack.sh" "$t/stack/"
cat > "$t/bin/docker" <<'X'
#!/usr/bin/env bash
echo "$*" >> "$LOG"
if [ -n "${BROKEN:-}" ] && [[ "$*" == *"$BROKEN"* ]]; then exit 1; fi
case "$*" in
  *"ps --services"*) printf '%s\n' api $RUNNING ;;
  *"config --services"*) printf '%s\n' api worker $KNOWN ;;
esac
X
chmod +x "$t/bin/docker"; export PATH="$t/bin:$PATH" LOG="$t/log"
run() { : > "$LOG"; env "$@" bash "$t/stack/start-stack.sh" || fail "start-stack.sh"; }
run RUNNING="plugin-a plugin-old" KNOWN="plugin-a plugin-b"
grep -Fxq "compose --profile plugins pull" "$LOG" && grep -Fxq "compose up -d --remove-orphans" "$LOG" || fail "the core"
[ ! -s "$t/stack/secrets/plugin-bank.key" ] && ! grep -q import-plugin-key "$LOG" || fail "a key that isn't there was taken over"
grep -Fxq "compose --profile plugins up -d --no-start --no-deps plugin-a plugin-b" "$LOG" || fail "all of them are put there: $(cat "$LOG")"
[ "$(grep -c ' start ' "$LOG")" = 1 ] && grep -Fxq "compose --profile plugins start plugin-a" "$LOG" || fail "only what ran is started: $(cat "$LOG")"
mkdir "$t/stack/secrets"; echo k > "$t/stack/secrets/plugin-bank.key"; run RUNNING= KNOWN=plugin-a
[ "$(grep -n import-plugin-key "$LOG" | cut -d: -f1)" -lt "$(grep -n 'up -d --remove-orphans' "$LOG" | cut -d: -f1)" ] || fail "the plugin's key comes before the start"
for broken in "ps --services" "config --services"; do
  if env BROKEN="$broken" RUNNING=plugin-a KNOWN=plugin-a bash "$t/stack/start-stack.sh" > /dev/null 2>&1; then fail "a good release although Docker failed at: $broken"; fi
done
if env CTRACK_RETRY_SECONDS=0 BROKEN="plugins pull" RUNNING= KNOWN= bash "$t/stack/start-stack.sh" > /dev/null 2>&1; then fail "a good release without its images"; fi
run RUNNING= KNOWN=; if grep -Eq "no-start| start " "$LOG"; then fail "nothing to do without plugins"; fi
echo ok
