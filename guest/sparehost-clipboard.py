#!/usr/bin/python3
"""Sync clipboard's end inside an Ubuntu machine.

It runs in the person's own session (started when they sign in) and opens the machine's own direct line to the host: a
virtio-serial port that inside only this person may open. Each message is a 4-byte length and one JSON object; pictures
are PNG, written as base64. Sparehost says when sync is on (its "Sync clipboard" switch, off unless the person turned it
on). While it is on, text and pictures copied here go to the host, and what is copied there comes here. Nothing is
written to a file or a log.

It reads the clipboard as an X11 program: the desktop passes copies between its Wayland and X11 programs by itself, and
a Wayland program is only told about copies while its own window is in front.
"""
import os

os.environ["GDK_BACKEND"] = "x11"

import base64
import json
import queue
import struct
import threading
import time

import gi

gi.require_version("Gtk", "3.0")
gi.require_version("Gdk", "3.0")
gi.require_version("GdkPixbuf", "2.0")
from gi.repository import Gdk, GdkPixbuf, GLib, Gtk   # noqa: E402

BUILD = 1                     # the same in both helpers
PORT = "/dev/virtio-ports/io.sparehost.clipboard"
LIMIT = 64 * 1024 * 1024      # the most one copy may weigh
LONGEST = 2 * LIMIT           # ...and the longest message, with what JSON adds


class Sync:
    def __init__(self):
        self.clipboard = Gtk.Clipboard.get(Gdk.SELECTION_CLIPBOARD)
        self.line = None
        self.out = queue.Queue()
        self.on = False
        self.last = None        # the copy that last crossed, either way: it isn't sent back
        self.clipboard.connect("owner-change", self.copied)
        threading.Thread(target=self.listen, daemon=True).start()
        threading.Thread(target=self.write, daemon=True).start()

    # The line

    def send(self, message):
        """Written by a thread of its own: a write waits while the host is busy, and the desktop must not."""
        if self.line is not None:
            self.out.put((self.line, message))

    def write(self):
        while True:
            line, message = self.out.get()
            body = json.dumps(message, ensure_ascii=False).encode("utf-8", "replace")
            if len(body) > LONGEST:
                continue
            left = memoryview(struct.pack(">I", len(body)) + body)
            try:
                while left and line is self.line:
                    left = left[line.write(left):]
            except (OSError, ValueError):
                pass

    def read(self, line, count):
        parts = []
        while count > 0:
            part = line.read(min(count, 1 << 18))
            if not part:
                raise OSError("the line closed")
            parts.append(part)
            count -= len(part)
        return b"".join(parts)

    def listen(self):
        while True:
            line = None
            try:
                line = open(PORT, "r+b", buffering=0)
                self.line = line
                self.send({"t": "hello", "build": BUILD})
                while True:
                    (count,) = struct.unpack(">I", self.read(line, 4))
                    if count > LONGEST:
                        raise OSError("too long")
                    message = json.loads(self.read(line, count))
                    if isinstance(message, dict):
                        GLib.idle_add(self.heard, message)
            except (OSError, ValueError):
                pass
            finally:
                self.line = None
                if line is not None:
                    line.close()
                GLib.idle_add(self.heard, {"t": "state", "on": False})
            time.sleep(1)

    # From the host

    def heard(self, message):
        kind = message.get("t")
        if kind == "state":
            now = bool(message.get("on"))
            if now and not self.on:
                # What was copied here before sync was on stays here.
                self.last = ("skip-next", None)
                self.clipboard.request_text(self.remember)
            self.on = now
        elif kind == "clip" and self.on:
            self.put(message)
        return False

    def remember(self, clipboard, text):
        if self.last == ("skip-next", None):
            self.last = ("text", text) if text else None

    def put(self, copy):
        text, packed = copy.get("text"), copy.get("png")
        if isinstance(text, str) and text:
            self.last = ("text", text)
            self.clipboard.set_text(text, -1)
            self.clipboard.store()
        elif isinstance(packed, str) and packed:
            try:
                loader = GdkPixbuf.PixbufLoader()
                loader.write(base64.b64decode(packed))
                loader.close()
                picture = loader.get_pixbuf()
            except (GLib.Error, ValueError):
                return
            if picture is not None:
                self.last = self.mark(picture)
                self.clipboard.set_image(picture)
                self.clipboard.store()

    def mark(self, picture):
        return ("picture", (picture.get_width(), picture.get_height(), picture.get_pixels()))

    # From here

    def copied(self, clipboard, event):
        if not self.on:
            return
        if clipboard.wait_is_text_available():
            clipboard.request_text(self.send_text)
        elif clipboard.wait_is_image_available():
            clipboard.request_image(self.send_picture)

    def send_text(self, clipboard, text):
        if not self.on or not text or self.last == ("text", text):
            return
        if len(text.encode("utf-8", "replace")) > LIMIT:
            return
        self.last = ("text", text)
        self.send({"t": "clip", "text": text})

    def send_picture(self, clipboard, picture):
        if not self.on or picture is None:
            return
        mark = self.mark(picture)
        if self.last == mark:
            return
        done, data = picture.save_to_bufferv("png", [], [])
        if not done or len(data) > LIMIT:
            return
        self.last = mark
        self.send({"t": "clip", "png": base64.b64encode(bytes(data)).decode("ascii")})


def main():
    Gtk.init([])
    sync = Sync()   # kept for as long as the session lasts
    Gtk.main()
    del sync


if __name__ == "__main__":
    main()
