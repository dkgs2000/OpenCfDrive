# The SFTP server of -Backend sftp-openssh (see docs/testing.md): OpenSSH from
# Ubuntu's packages, with the configuration they install, and one user. Built
# once, and again for a newer OpenSSH; a run downloads nothing:
#
#   docker build -t opencfdrive-e2e-openssh -f scripts\tests\E2E-OpenSSH.Dockerfile scripts\tests
#
# The password is for test runs only: the harness publishes the port on
# 127.0.0.1 alone, for as long as a run takes.
FROM ubuntu:latest
RUN apt-get update -q && apt-get install -y -q --no-install-recommends openssh-server && rm -rf /var/lib/apt/lists/*
RUN mkdir -p /run/sshd /data && useradd -M -d /data -s /bin/bash demo && echo demo:demo | chpasswd && chown demo:demo /data
CMD ["/usr/sbin/sshd", "-D", "-e"]
