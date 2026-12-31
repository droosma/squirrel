# Stands in for the Proxmox Ubuntu 24.04 standard template in deploy/test/test-install.sh: systemd as PID 1, sshd enabled (the installer must remove it).
# test-install.sh starts it without --privileged, so setuid doas and nft meet the limits of an unprivileged LXC. The flags are the
# smallest set that boots systemd on a cgroup v2 host (without the cgroup flag, PID 1 exits at once; Docker 25 or later):
# --cgroupns=private (own cgroup root), --security-opt writable-cgroups=true (systemd needs a writable cgroup mount),
# --tmpfs /run and --tmpfs /run/lock (systemd writes there). The LXC template has no /usr/sbin/policy-rc.d, the Docker image has.
# socat is only for the terminals that stand in for the console.
# The apt settings are for the test only (#1174): a package server that does not answer fails an apt call of the installer
# after 30 s for each try, and apt names it.
FROM ubuntu:24.04
RUN printf 'Acquire::http::Timeout "30";\nAcquire::https::Timeout "30";\nAcquire::Retries "2";\n' > /etc/apt/apt.conf.d/99server-timeout
RUN apt-get update && apt-get install -y --no-install-recommends systemd systemd-sysv openssh-server cron procps iproute2 socat \
 && rm -f /usr/sbin/policy-rc.d && systemctl enable ssh
CMD ["/sbin/init"]
