# Stands in for the Proxmox Ubuntu 24.04 standard template in deploy/test/test-install.sh: systemd as PID 1, sshd enabled (the installer must remove it).
# test-install.sh starts it without --privileged, so setuid doas and nft meet the limits of an unprivileged LXC. The flags are the
# smallest set that boots systemd on a cgroup v2 host (without the cgroup flag, PID 1 exits at once; Docker 25 or later):
# --cgroupns=private (own cgroup root), --security-opt writable-cgroups=true (systemd needs a writable cgroup mount),
# --tmpfs /run and --tmpfs /run/lock (systemd writes there). The LXC template has no /usr/sbin/policy-rc.d, the Docker image has.
# socat is only for the terminals that stand in for the console.
FROM ubuntu:24.04
RUN apt-get update && apt-get install -y --no-install-recommends systemd systemd-sysv openssh-server cron procps iproute2 socat \
 && rm -f /usr/sbin/policy-rc.d && systemctl enable ssh
CMD ["/sbin/init"]
