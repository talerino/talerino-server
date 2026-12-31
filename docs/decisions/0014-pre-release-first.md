# 0014 A pre-release first, then the same build for everybody
Date: 2026-12-31. Status: accepted.

**Context.** Every release was at once `latest` for whoever installs or updates. Now that others run Talerino, a mistake would reach them the moment we make it, and GitHub, ghcr.io and Docker Hub could show different versions.

**Decision.** (1) `release` publishes a pre-release, `next`, after our own server runs it. (2) `stable` moves `latest` everywhere to a build that is there already; nothing is built again. (3) The stack file that people download names its build. (4) The database is copied before an update changes it.

**Not chosen.** Two branches or two builds: what people get would not be what was tried. Version numbers like 1.2: the line of build numbers says all that programs need (versions.md). Updates by themselves on people's servers.

**Consequences.** Two runs instead of one, and a decision in between. People who want new things early take the pre-release's file.
