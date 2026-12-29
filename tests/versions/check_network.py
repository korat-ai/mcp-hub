"""The computer with a server loses its network without a word, as when a laptop changes its Wi-Fi.

    python3 tests/versions/check_network.py <checkout>

Nothing closes the open connection, so the hub still has it when the computer connects anew. Two apps
wait for an answer at that moment: one uses `korat connect` with encryption, the other the hub's own
endpoint. Both have to hear that nobody will answer, and their next request has to work. Uses the hub,
its surroundings and the CLI of check_versions.py. Prints the outcome, and ends with 1 when something
else happens.
"""

import socket
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from check_versions import PROTOCOL_ERROR, RESULT, WORKS
from check_versions import App, Computer, Database, Report, Stage
from check_versions import expect, expect_call, run, set_up_encryption, wait_for

# The CLI drops a connection after 45 seconds of silence and connects again at once.
RETURN = 90.0
# An app hears that its request is lost as soon as the publisher is back.
SOON = 10.0


class Network:
    """The way from one computer to the hub's gateway."""

    def __init__(self, gateway: str) -> None:
        self._gateway = ("127.0.0.1", int(gateway.rsplit(":", 1)[1]))
        self._listener = socket.create_server(("127.0.0.1", 0))
        self._open: list[socket.socket] = []
        self._silent: list[socket.socket] = []
        self._changed = threading.Lock()
        self.address = f"http://localhost:{self._listener.getsockname()[1]}"
        threading.Thread(target=self._accept, daemon=True).start()

    def go_silent(self) -> None:
        """What is open stays open at both ends and delivers nothing any more. New connections work."""
        with self._changed:
            self._silent += self._open
            self._open.clear()

    def forget(self) -> None:
        """Long after that, the ends notice it."""
        for end in self._silent:
            end.close()

    def _accept(self) -> None:
        while True:
            near, _ = self._listener.accept()
            far = socket.create_connection(self._gateway)
            with self._changed:
                self._open += (near, far)
            for source, target in ((near, far), (far, near)):
                threading.Thread(target=self._carry, args=(source, target), daemon=True).start()

    def _carry(self, source: socket.socket, target: socket.socket) -> None:
        try:
            while data := source.recv(65536):
                with self._changed:
                    if source in self._silent:
                        return
                target.sendall(data)
            target.shutdown(socket.SHUT_WR)
        except OSError:
            pass  # one of the two has closed it


def check(stage: Stage, checkout: Path, report: Report) -> None:
    network = Network(stage.gateway)
    publisher, person = Computer("publisher", checkout, stage), Computer("app", checkout, stage)
    publisher.sign_in(network.address)
    publisher.add("diary", "--encrypted-only")
    publisher.add("notes")
    up = publisher.publish("diary", "notes")
    code, text = set_up_encryption(stage, person, "diary")
    expect(code == 0, f"The setup ended with {code}:\n{text}")
    app = App(stage.owner)

    with person.connect("diary") as connector, ThreadPoolExecutor() as at_once:
        def used() -> None:
            expect_call(connector.read_note())
            expect_call(app.ask_and_use("notes"))
        report.check(WORKS, "one app uses `korat connect`, another the hub's own endpoint", used)

        def lost() -> None:
            through_connect = connector.ask_for_note(seconds=600)
            at_the_hub = at_once.submit(app.use, "notes__read_note", {"id": "7", "seconds": 600})
            for server in ("diary", "notes"):
                wait_for(f"the request at '{server}'", lambda: publisher.events(server)[2:] == ["called"] or None)
            network.go_silent()
            wait_for("the publisher", lambda: up.text.count("published: 'notes'") == 2 or None, RETURN)
            deadline = time.monotonic() + SOON  # one for both
            answer = connector.answer(through_connect, SOON)
            expect(answer.kind == PROTOCOL_ERROR, f"`korat connect` got {answer}.")
            answer = at_the_hub.result(max(deadline - time.monotonic(), 0))
            expect(answer.kind != RESULT, f"The app at the hub got {answer}.")
            print(f"  both had heard it {time.monotonic() - deadline + SOON:.1f} s after the publisher was back, "
                  f"of {SOON:.0f} s allowed", flush=True)
        report.check(WORKS, "the network goes silent under a request of each: both get an error, not silence", lost)

        def back() -> None:
            expect_call(connector.read_note(SOON))
            expect_call(app.use("notes__read_note", {"id": "7"}))
            for server in ("diary", "notes"):
                events = publisher.events(server)
                expect(events[3:] == ["started", "called"], f"A request to '{server}' was repeated: {events}")
        report.check(WORKS, "the same apps call the same tools again, and no request ran twice", back)

        def much_later() -> None:
            network.forget()
            time.sleep(3)
            expect_call(connector.read_note(SOON))
            expect_call(app.use("notes__read_note", {"id": "7"}))
            for server in ("diary", "notes"):
                events = publisher.events(server)
                expect(events[5:] == ["called"], f"The session with '{server}' did not go on: {events}")
        report.check(WORKS, "the hub notices the end of the earlier connection: the sessions go on", much_later)


def main() -> int:
    if len(sys.argv) != 2:
        print(__doc__, file=sys.stderr)
        return 2
    checkout = Path(sys.argv[1]).resolve()

    def checks(database: Database, directory: Path, report: Report) -> None:
        with Stage(checkout, database, directory / "network") as stage:
            check(stage, checkout, report)
    return run(checks)


if __name__ == "__main__":
    sys.exit(main())
