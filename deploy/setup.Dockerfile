# What install.sh needs of one version, in one image: the stack files. Nothing runs in it.
# The folder is made by make-setup.sh.
FROM scratch
COPY . /setup/
