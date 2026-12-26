#!/usr/bin/env python3
"""Runs a command in a pseudo-terminal and presses keys. For deploy/test/test-ct.sh.

usage: pty-keys.py <rows> <cols> <output file> <step>... -- <command>...
steps: expect:<text>  wait until the text is on the terminal, after the last match and the last keys
       send:<keys>    with Python escapes, for example send:\\x1b[B
       type:<keys>    as send, at once, before the screen is there
       sleep:<seconds>
       resize:<rows>x<cols>
       hup            SIGHUP to the foreground process group, as a closed window does
"""
import codecs
import fcntl
import os
import pty
import re
import select
import signal
import struct
import sys
import termios
import time

LIMIT = 40


def set_size(fd, rows, cols):
    fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", rows, cols, 0, 0))


def main():
    split = sys.argv.index("--")
    rows, cols, log = int(sys.argv[1]), int(sys.argv[2]), sys.argv[3]
    steps, command = sys.argv[4:split], sys.argv[split + 1:]
    master, slave = pty.openpty()
    set_size(slave, rows, cols)
    child = os.fork()
    if child == 0:
        os.close(master)
        os.setsid()
        fcntl.ioctl(slave, termios.TIOCSCTTY, 0)
        for stream in (0, 1, 2):
            os.dup2(slave, stream)
        if slave > 2:
            os.close(slave)
        os.execvp(command[0], command)
    os.close(slave)
    output = bytearray()

    def pump(timeout):
        if not select.select([master], [], [], timeout)[0]:
            return True
        try:
            data = os.read(master, 65536)
        except OSError:
            return False
        output.extend(data)
        return bool(data)

    def text():
        return re.sub(r"\x1b\[[0-9;?]*[A-Za-z]", "", output.decode("utf-8", "replace")).replace("\r", "")

    def settle():
        # What the last key drew is not the answer to the next one.
        while select.select([master], [], [], 0.15)[0] and pump(0):
            pass

    seen, failure = 0, ""
    for step in steps:
        kind, _, value = step.partition(":")
        if kind == "expect":
            end = time.time() + LIMIT
            while text().find(value, seen) < 0:
                if time.time() > end or not pump(0.1):
                    failure = f"not seen: {value}"
                    break
            if failure:
                break
            seen = text().find(value, seen) + len(value)
        elif kind in ("send", "type"):
            if kind == "send":
                settle()
                seen = len(text())
            os.write(master, codecs.decode(value, "unicode_escape").encode("latin-1"))
        elif kind == "sleep":
            end = time.time() + float(value)
            while time.time() < end:
                pump(0.05)
        elif kind == "resize":
            new_rows, new_cols = value.split("x")
            set_size(master, int(new_rows), int(new_cols))
        elif kind == "hup":
            os.killpg(os.tcgetpgrp(master), signal.SIGHUP)

    end = time.time() + LIMIT
    status = None
    while time.time() < end:
        pid, state = os.waitpid(child, os.WNOHANG)
        if pid:
            status = os.waitstatus_to_exitcode(state)
            break
        if not failure:
            pump(0.1)
        else:
            break
    while status is not None and select.select([master], [], [], 0.3)[0] and pump(0):
        pass
    if status is None:
        os.killpg(child, signal.SIGKILL)
        failure = failure or "the command did not end"
    with open(log, "wb") as handle:
        handle.write(output)
    if failure:
        print(failure, file=sys.stderr)
        return 1
    return status


sys.exit(main())
