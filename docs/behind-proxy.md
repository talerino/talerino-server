# Behind a reverse proxy
Summary: Talerino on a computer whose ports 80 and 443 belong to another reverse proxy already, such as Nginx, Nginx Proxy Manager, Traefik or a NAS. One more file and three lines in .env; the proxy has the certificate.
Code: deploy/behind-proxy.yml, deploy/behind-proxy.test.sh
Related: easy-install.md, tls-and-dns.md, auth.md, server-hardening.md
Last updated: 2027-01-01

Talerino comes with a web server of its own that gets the certificate by itself. That is the simplest way, and better where nothing else needs the ports. Use this page only if you run a reverse proxy already. It works from version 123 on and needs Docker Compose 2.24.4 or newer (`docker compose version`).

## Set it up

1. Beside `docker-compose.yml`:

   ```bash
   curl -fsSLO https://raw.githubusercontent.com/talerino/talerino-server/main/deploy/behind-proxy.yml
   ```

2. In `.env`, with your own name in the first line:

   ```
   CTRACK_DOMAIN=budget.example.com
   COMPOSE_FILE=docker-compose.yml:behind-proxy.yml
   PROXY_ADDRESS=private_ranges
   ```

   This is for a proxy on the same computer. On another one, see the table.

3. `docker compose up -d`. Only the web server starts anew; data and settings stay.
4. Set up the proxy as below, and open the address.

| Where the proxy runs | In `.env` | Where it sends people |
|---|---|---|
| On the same computer | `PROXY_ADDRESS=private_ranges` | `http://127.0.0.1:8088` |
| On the same computer, in Docker | `PROXY_ADDRESS=private_ranges` | `http://talerino`, after `docker network connect talerino-proxy <its container>` |
| On another computer at home | `PROXY_ADDRESS=` the proxy's address, such as `192.168.1.5`, and `PROXY_LISTEN=` this computer's address and a port, such as `192.168.1.10:8088` | `http://192.168.1.10:8088` |

Another free port on the same computer: `PROXY_LISTEN=127.0.0.1:9000`.

**Never use `private_ranges` together with a `PROXY_LISTEN` that others can reach.** Everybody in your network would then count as the proxy, and could say they come from anywhere.

The way from the proxy to Talerino isn't encrypted. Keep both on one computer or in a network that you trust.

## What the proxy has to do

- Have the certificate for the name, and send `http` to `https`.
- Pass on the name that people opened (`Host`).
- Add the visitor's address to `X-Forwarded-For`, at the end, or put it there as the only one. Talerino believes the last address only. Wrong passwords are limited by it: if it is missing, everybody counts as one visitor, and one person's mistakes make all of them wait.
- Let through uploads of 30 MB, or more if you allow larger documents.

**Nginx**, in the `server` block for the name:

```nginx
client_max_body_size 30m;
location / {
  proxy_pass http://127.0.0.1:8088;
  proxy_set_header Host $host;
  proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
}
```

**Nginx Proxy Manager** sends both headers by itself. Add a proxy host with the scheme `http`, the host `talerino` and the port `80`, turn on *Force SSL*, and put `client_max_body_size 30m;` under *Advanced*. Connect its container first, as in the table. To keep the connection when that container is made anew, add the network `talerino-proxy` to its own stack file as `external: true`.

**Traefik** sends both by itself. Connect its container as in the table and name `http://talerino` as the service's address.

**Two proxies one behind the other**, or a service like Cloudflare in front: the last one has to find out the visitor's real address (in Nginx `set_real_ip_from` and `real_ip_header`), or everybody seems to come from the first one. A service that has the certificate can read everything that goes through it.

## Afterwards

- **Admin console:** only at `http://localhost:8081` on that computer or at `ADMIN_BIND`. Port 8443 isn't used. Don't put the console behind the proxy.
- **Updating:** as in easy-install.md. After fetching `behind-proxy.yml` itself again: `docker compose up -d --force-recreate caddy`. Don't use `install.sh` with this file; it starts Talerino's own web server settings.
- **Back to without it:** take the lines of step 2 out of `.env`, except for the name, free the ports 80, 443 and 8443, and `docker compose up -d`.

| What you see | Why |
|---|---|
| "The proxy has to pass on the name" | The header `Host` is missing, or `CTRACK_DOMAIN` is another name |
| The proxy says 502 | Talerino hangs up because the proxy isn't at `PROXY_ADDRESS`, or the proxy sends people to the wrong port. `docker compose ps caddy` shows the port |
| Large documents are refused | The proxy's limit for uploads |
| Somebody has to wait to sign in after other people's wrong passwords | `X-Forwarded-For` is missing, or there is another proxy in front of yours |

CI puts a real Nginx in front, with the lines above, and tries to get around the limits with made-up addresses: with the newest version that people have, and with what comes next.
