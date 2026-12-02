#!/bin/sh
# The SFTP server of -Backend sftp-openssh in CI (E2E-Setup-Wsl.ps1), set up as
# E2E-OpenSSH.Dockerfile does it: OpenSSH from Ubuntu's packages, with the
# configuration they install, and one user.
# The password is for test runs only: the harness has the server listen on
# 127.0.0.1 alone, for as long as a run takes.
set -e
export DEBIAN_FRONTEND=noninteractive

# No service is started by the installation: there is nothing to start it.
printf '#!/bin/sh\nexit 101\n' > /usr/sbin/policy-rc.d
chmod +x /usr/sbin/policy-rc.d

apt-get update -q
apt-get install -y -q --no-install-recommends openssh-server procps
rm -rf /var/lib/apt/lists/*
mkdir -p /run/sshd /data
useradd -M -d /data -s /bin/bash demo
echo demo:demo | chpasswd
chown demo:demo /data
