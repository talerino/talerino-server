# Installing Talerino
Summary: Talerino on any computer with Docker: two files, one command. Which address to choose, updating, backups, moving, removing. For a public server with hardening and automatic releases there is install.md.
Code: deploy/docker-compose.yml, deploy/.env.example, src/Ctrack.Migrator/Prepare.cs, deploy/two-files.test.sh, deploy/install.sh, deploy/install.test.sh, deploy/update.test.sh, deploy/make-setup.sh, deploy/setup.Dockerfile
Related: install.md (a server on the internet, step by step), deployment.md ("Passwords and keys"), operations.md, admin.md, backups.md, tls-and-dns.md
Last updated: 2026-12-31

**You need:** a computer that stays on, with 64-bit Linux, 1 GB of free memory, and [Docker](https://docs.docker.com/engine/install/) with Compose. Ports 80, 443 and 8443 must be free. Intel and AMD processors work, and ARM: a Raspberry Pi with the 64-bit system (4 GB of memory are comfortable, and an SSD lasts longer than an SD card), or a NAS with Docker. The receipt agent still needs an Intel or AMD computer; it can be another one.

## Install

1. Make a folder and put the stack file into it:

   ```bash
   mkdir talerino && cd talerino
   curl -fsSLO https://github.com/talerino/talerino-server/releases/latest/download/docker-compose.yml
   ```

2. Beside it, a file `.env` with the address people will open (table below):

   ```
   CTRACK_DOMAIN=budget.example.com
   ```

3. Start it, and make a link for your own account:

   ```bash
   docker compose up -d
   docker compose run --rm migrator invite you@example.com "Your name"
   ```

   Open the link and choose your password.

4. Print the passwords and keys that were made for this installation, and put them into your password manager:

   ```bash
   docker compose run --rm prepare show-keys
   ```

   Without them, stored documents can't be opened and nobody can sign in, not even from a backup.

Everything else `.env` can say is in [.env.example](../deploy/.env.example). None of it is needed.

## Which address

| Address | Works from | Certificate |
|---|---|---|
| A name of your own, like `budget.example.com` | everywhere, if ports 80 and 443 reach this computer from the internet | from Let's Encrypt, by itself |
| The computer's address at home, like `192.168.1.10` | your home network | made by Talerino itself; each browser warns once |
| `localhost` | this computer only | as above |

With a certificate that browsers don't know, Talerino can't be installed on a phone like an app. For everyday use choose a name of your own. If the computer is reachable from the internet, read server-hardening.md first.

Another web server or a reverse proxy on ports 80 and 443 can't be used in front of it yet.

## Afterwards

The data is in Docker's volumes (`docker volume ls`, those that start with `ctrack_`), not in the folder.

- **Update:** fetch the stack file again (the second command of step 1), then `docker compose up -d`. The file names the version, so both always fit. Settings, keys and data stay, and the database is copied before it changes (operations.md, Undo an update). A line `CTRACK_VERSION=` in `.env` would hold the old version: take it out. If you use a plugin, bring it to the new version too, then start it again in the admin console:

  ```bash
  docker compose --profile plugins pull
  docker compose --profile plugins up -d --no-start --no-deps plugin-bank plugin-example
  ```
- **Try what is coming:** the file from a [pre-release](https://github.com/talerino/talerino-server/releases) instead of the latest. Going back from one can mean undoing its update.
- **Another person:** `docker compose run --rm migrator invite name@example.com` prints a link for them.
- **Admin console:** `docker compose run --rm admin create-admin yourname`, then `http://localhost:8081` on that computer. From another one: `ssh -L 8081:localhost:8081 you@computer`. admin.md
- **Backups:** nothing is backed up before you set it up. See below.
- **Stop:** `docker compose down`. **Remove everything, data and keys included:** `docker compose --profile plugins down -v`, then delete the folder.
- **Move to another computer:** restore a backup there (operations.md, Real restore). The lines from step 4 go into its `.env` before the first start.

If it doesn't start: `docker compose logs prepare postgres migrator api`. "There is a database already" means that the volume with the keys is gone or damaged: put the lines from step 4 into `.env`.

## Backup and restore

Do this before you enter anything you would miss.

1. On your own computer, not on the server, install [age](https://github.com/FiloSottile/age/releases) and make a recovery key: `age-keygen -pq=false -o talerino-key.txt`. (Without `-pq=false`, age 1.4 and newer make a longer kind, `age1pq…`, which Talerino can't use yet. A version that doesn't know `-pq` is older: leave it out.) Keep the file in your password manager. Without it no backup can be opened, by anyone.
2. Put the public key it prints (`age1…`) into `.env` as `BACKUP_AGE_RECIPIENT=age1…`, then `docker compose up -d`.
3. In the admin console open **Backups**, get a pairing code, and pair the backup program on a computer that isn't the server. Set the folder and the schedule there. It fetches encrypted copies by itself from then on (backups.md).
4. Prove once that a copy can be restored, and again every three months: `restore-check.sh` opens it in a throw-away database and says GOOD or what is wrong (operations.md, Restore test). A copy that was never tried isn't a backup yet.

After a loss: install as above on a new computer, with the lines from `show-keys` in `.env` before the first start, then follow operations.md, Real restore. The copy holds the database, the documents and the keys that open them.

## With a script instead

`install.sh` does the same and checks the computer first (Docker, free ports, processor). It asks for the address, your e-mail address and your name.

```bash
curl -fsSLO https://raw.githubusercontent.com/talerino/talerino-server/main/deploy/install.sh
bash install.sh
```

Everything is in `~/talerino`, or in the folder you name: `bash install.sh /srv/talerino`. Run it again to update. A certain version: `TALERINO_VERSION=112 bash install.sh`. Without questions: `TALERINO_ADDRESS`, `TALERINO_EMAIL` and `TALERINO_NAME`.

It takes the stack files from an image that each release makes, `ctrack-setup`, and refuses to install beside data that is there already. Installations that were made with it before the two files go on with it, or with the two files: their passwords stand in `.env` and count.

CI installs both ways and updates from the newest published version on every pull request, on an Intel and on an ARM machine (job `easy-install`).
