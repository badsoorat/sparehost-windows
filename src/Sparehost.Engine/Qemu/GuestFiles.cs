namespace Sparehost.Engine.Qemu;

/// <summary>
/// Sparehost's helpers inside an Ubuntu machine, as they are in guest/. Written by tools/qemu-dev/embed-guest.py: change the
/// files there, not here, and count BUILD up in both.
/// </summary>
static class GuestFiles
{
    public const string AgentName = "sparehost-agent.py", ClipboardName = "sparehost-clipboard.py";
    public const int Build = 1;

    public const string Agent = """"
        #!/usr/bin/python3
        """Sparehost's helper inside an Ubuntu machine.

        It runs as the system (a systemd service the first start set up). It opens the machine's own direct line to the host (a
        virtio-serial port that only the host and this machine share: no network, nothing anyone else can reach, and inside only
        the system may open it) and answers what Sparehost asks: its state, Make it passwordless, Keep it awake, Shut Down, and
        taking a newer version of Sparehost's helpers. Each message is a 4-byte length and one JSON object.
        """
        import configparser
        import json
        import os
        import pwd
        import shutil
        import struct
        import subprocess
        import sys
        import time

        BUILD = 1           # the same in both helpers; Sparehost sends its own when they are newer
        PORT = "/dev/virtio-ports/io.sparehost.agent"
        LIMIT = 1 << 20     # the longest question
        FOLDER = "/usr/local/lib/sparehost"
        HELPERS = ("sparehost-agent.py", "sparehost-clipboard.py")
        ACCOUNT_FILE = "/etc/sparehost/account"
        GDM = "/etc/gdm3/custom.conf"
        AWAKE = "/etc/dconf/db/local.d/00-sparehost-awake"
        SUDO = "/etc/sudoers.d/90-sparehost-passwordless"
        # GNOME's settings groups.
        GNOME = "org/gnome/" + "desktop"
        AWAKE_TEXT = f"""[{GNOME}/session]
        idle-delay=uint32 0
        [{GNOME}/screensaver]
        lock-enabled=false
        [org/gnome/settings-daemon/plugins/power]
        sleep-inactive-ac-type='nothing'
        """


        def run(*command, text=None):
            return subprocess.run(command, input=text, capture_output=True, text=True, timeout=60)


        def account():
            """The account the first start made; else the first person's account on this machine."""
            try:
                with open(ACCOUNT_FILE) as file:
                    name = file.read().strip()
                pwd.getpwnam(name)
                return name
            except (OSError, KeyError):
                people = sorted((p for p in pwd.getpwall() if 1000 <= p.pw_uid < 60000), key=lambda p: p.pw_uid)
                return people[0].pw_name if people else ""


        def password_state(name):
            """P: has a password. NP: none. L: locked."""
            parts = run("passwd", "-S", name).stdout.split()
            return parts[1] if len(parts) > 1 else "L"


        def gdm():
            parser = configparser.ConfigParser(interpolation=None, strict=False)
            parser.optionxform = str
            try:
                parser.read(GDM)
            except configparser.Error:
                pass
            return parser


        def signs_in_by_itself(name):
            parser = gdm()
            return (parser.get("daemon", "AutomaticLoginEnable", fallback="false").strip().lower() == "true"
                    and parser.get("daemon", "AutomaticLogin", fallback="").strip() == name)


        def set_signs_in_by_itself(name, on):
            parser = gdm()
            if not parser.has_section("daemon"):
                parser.add_section("daemon")
            parser.set("daemon", "AutomaticLoginEnable", "true" if on else "false")
            parser.set("daemon", "AutomaticLogin", name)
            os.makedirs(os.path.dirname(GDM), exist_ok=True)
            with open(GDM + ".sparehost", "w") as file:
                parser.write(file, space_around_delimiters=False)
            os.replace(GDM + ".sparehost", GDM)


        def set_admin_asks(name, asks):
            """Without a password, admin commands (sudo) don't ask; with one, they ask for it."""
            if asks:
                if os.path.exists(SUDO):
                    os.remove(SUDO)
                return
            draft = "/run/sparehost-sudo"
            with open(draft, "w") as file:
                file.write(name + " ALL=(ALL) NOPASSWD:ALL\n")
            # A rule sudo can't read would lock admin commands: sudo's own checker reads it first.
            if run("visudo", "-cf", draft).returncode == 0:
                os.chmod(draft, 0o440)
                shutil.move(draft, SUDO)
            elif os.path.exists(draft):
                os.remove(draft)


        def version():
            try:
                with open("/etc/os-release") as file:
                    for line in file:
                        if line.startswith("VERSION_ID="):
                            return line.split("=", 1)[1].strip().strip('"')
            except OSError:
                pass
            return ""


        def state():
            name = account()
            password = password_state(name) if name else "L"
            return {
                "build": str(BUILD),
                "account": "local",
                "name": name,
                "version": version(),
                "hasPassword": "true" if password == "P" else "false",
                "passwordless": "true" if password == "NP" and signs_in_by_itself(name) else "false",
                "awake": "true" if os.path.exists(AWAKE) else "false",
            }


        def passwordless(on, new_password):
            name = account()
            if not name:
                raise RuntimeError("This Ubuntu has no account of a person.")
            steps = []
            if on:
                done = run("passwd", "-d", name)
                if done.returncode != 0:
                    raise RuntimeError("Ubuntu didn't remove the password: " + done.stderr.strip()[:200])
                steps.append("OK|Its password is removed.")
                set_signs_in_by_itself(name, True)
                steps.append("OK|It signs in by itself when it starts.")
                set_admin_asks(name, False)
                steps.append("OK|Admin commands don't ask for a password.")
            else:
                if not new_password or "\n" in new_password or ":" in name:
                    raise RuntimeError("A new password is needed.")
                done = run("chpasswd", text=name + ":" + new_password + "\n")
                if done.returncode != 0:
                    raise RuntimeError("Ubuntu didn't take that password: " + done.stderr.strip()[:200])
                steps.append("OK|It has the new password.")
                set_signs_in_by_itself(name, False)
                steps.append("OK|It asks for the password when it starts.")
                set_admin_asks(name, True)
                steps.append("OK|Admin commands ask for the password.")
            return steps


        def awake(on):
            if on:
                os.makedirs(os.path.dirname(AWAKE), exist_ok=True)
                os.makedirs("/etc/dconf/profile", exist_ok=True)
                if not os.path.exists("/etc/dconf/profile/user"):
                    with open("/etc/dconf/profile/user", "w") as file:
                        file.write("user-db:user\nsystem-db:local\n")
                with open(AWAKE, "w") as file:
                    file.write(AWAKE_TEXT)
            elif os.path.exists(AWAKE):
                os.remove(AWAKE)
            run("dconf", "update")
            return ["OK|Its display stays on, and it never sleeps." if on else "OK|It follows Ubuntu's own power settings again."]


        def update(message):
            """Newer helpers from Sparehost. This one starts again by itself; the clipboard's starts at the next sign-in."""
            texts = {name: message.get(name) for name in HELPERS}
            for name, text in texts.items():
                if not isinstance(text, str):
                    raise RuntimeError("The helpers didn't arrive whole.")
                compile(text, name, "exec")     # never replace a helper that works with one that can't even start
            for name, text in texts.items():
                path = os.path.join(FOLDER, name)
                with open(path + ".part", "w", encoding="utf-8") as file:
                    file.write(text)
                os.chmod(path + ".part", 0o755)
                os.replace(path + ".part", path)


        def answer(message):
            verb = message.get("do", "")
            if verb == "state":
                return state()
            if verb == "passwordless":
                steps = passwordless(message.get("on") == "true", message.get("newPassword", ""))
            elif verb == "awake":
                steps = awake(message.get("on") == "true")
            elif verb == "shutdown":
                subprocess.Popen(["systemctl", "--no-block", "poweroff"])
                return {}
            else:
                raise RuntimeError("Sparehost's helper in this Ubuntu doesn't know '%s'." % verb[:40])
            values = state()
            values["steps"] = "\n".join(steps)
            return values


        def read(line, count):
            parts = []
            while count > 0:
                part = os.read(line, min(count, 1 << 16))
                if not part:
                    raise OSError("the line closed")
                parts.append(part)
                count -= len(part)
            return b"".join(parts)


        def write(line, message):
            body = json.dumps(message).encode("utf-8")
            left = memoryview(struct.pack(">I", len(body)) + body)
            while left:
                left = left[os.write(line, left):]


        def serve(line):
            while True:
                (count,) = struct.unpack(">I", read(line, 4))
                if count > LIMIT:
                    raise OSError("too long")
                message = json.loads(read(line, count))
                if not isinstance(message, dict):
                    continue
                reply = {"id": str(message.get("id", ""))}
                again = message.get("do") == "update"
                try:
                    if again:
                        update(message)
                    else:
                        reply.update(answer(message))
                    reply["ok"] = "true"
                except Exception as error:   # said to Sparehost, which shows it to the person
                    again = False
                    reply["ok"] = "false"
                    reply["error"] = str(error)[:300]
                write(line, reply)
                if again:
                    os.close(line)
                    os.execv(sys.executable, [sys.executable, os.path.join(FOLDER, HELPERS[0])])


        def main():
            while True:
                try:
                    line = os.open(PORT, os.O_RDWR | os.O_CLOEXEC)
                    try:
                        serve(line)
                    finally:
                        os.close(line)
                except (OSError, ValueError):   # not there yet, or the host let go
                    pass
                time.sleep(1)


        if __name__ == "__main__":
            main()

        """";

    public const string Clipboard = """"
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

        """";
}
