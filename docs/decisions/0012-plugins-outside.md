# 0012 Plugins in repositories of their own
Date: 2026-12-31. Status: accepted. Adds to 0010 and 0011.

**Context.** Talerino works without any plugin, but their code, tests and images were built and released with it. Whoever wants to look at the program that holds people's bank keys should be able to read just that.

**Decision.** (1) Each plugin has a repository, an image and numbers of its own. (2) Its description, the limit of what it may do, stays in Talerino's repository. (3) The stack file names the exact build of each plugin. (4) A plugin's repository has Talerino as a git submodule for the parts it is made of.

**Not chosen.** A package for the shared parts on nuget.org: another account and key to look after, for parts that only our own plugins use. `latest` in the stack file: a plugin could change under a server that was never tested with it.

**Consequences.** A new build of a plugin needs a change of one line here to reach people. Shared parts that change have to keep both plugins building.
