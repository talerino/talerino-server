# 0011 One image for the server, one for each plugin
Date: 2026-12-30. Status: accepted.

**Context.** Each of the five programs had an image, and the web app was copied to the server beside them. Whoever installs Talerino needs all of them in the same version, each package has to be public in every place it is published, and without our scripts there was no web app.

**Decision.** (1) `talerino-server` holds the five programs and the web app; the stack file says which part a container runs. (2) The API gives out the web app and its security headers, so any web server can be in front. (3) Plugins are not in it: each has an image, and later a repository, of its own.

**Not chosen.** One container that runs everything: a break-in at the API would have the admin console's and the superuser's passwords and Docker's socket within reach. An image for each program, copied to more places: many packages that have to stay public and in step.

**Consequences.** Every container also holds the files of the other parts. They are public and hold no secret; what a container may do comes from its passwords, networks and volumes, which stay separate. A change in one part makes a new image for all. PostgreSQL's client and age are in the containers that face the internet too.
