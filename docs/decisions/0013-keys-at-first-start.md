# 0013 Passwords and keys are made at the first start
Date: 2026-12-31. Status: accepted.

**Context.** An installation needs eleven passwords and keys. A script made them and wrote them into `.env`, so nobody could install Talerino the usual way, with a stack file and one command. Every container's secrets stood in its settings, where `docker inspect` shows them.

**Decision.** (1) A step before all others, `prepare`, makes what is missing and keeps it in a volume. (2) It hands each container its own in a volume of its own. (3) `.env` counts before what is kept, so nothing changes for servers from before. (4) With a database but without its keys it stops everything.

**Not chosen.** Docker's `secrets` from files: the files would have to be made first, which is the script again. One volume with a folder for each container (`subpath`): needs Docker 26, and a NAS often has an older one. Default passwords: never. Keys made by each service for itself: the API would have to write what others read.

**Consequences.** Nine more volumes. `down -v` deletes the keys together with the data. People must save what `show-keys` prints; the encrypted backup holds those for documents and signing in too. A changed value in `.env` needs `--force-recreate`. An installation made this way can't go back to build 120 or earlier.
