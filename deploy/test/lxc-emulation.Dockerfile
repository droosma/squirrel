# Stands in for the Proxmox Alpine LXC template in deploy/test/test-install.sh: Alpine with OpenRC under BusyBox init (PID 1).
# openssh-server is added on purpose, so the test proves that the installer removes it.
FROM alpine:3.23
RUN apk add --no-cache alpine-base openssh-server \
 && sed -i '/getty/d' /etc/inittab \
 && sed -i 's/^#rc_sys=.*/rc_sys="lxc"/; s/^#rc_cgroup_mode=.*/rc_cgroup_mode="none"/' /etc/rc.conf \
 && rc-update add sshd default \
 && rc-update add syslog boot
CMD ["/sbin/init"]
