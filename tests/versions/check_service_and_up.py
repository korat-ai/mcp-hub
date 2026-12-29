"""`korat up` runs for a while beside the service of the same computer.

    python3 tests/versions/check_service_and_up.py <checkout>

The hub uses only one of the two, the one that has connected last. When `korat up` has ended, the service
has to serve the same apps again, and nobody restarts anything for that. One app uses `korat connect` with
encryption, the other the hub's own endpoint. `korat up` once ends as with Ctrl+C, and once it stops
without a word. For both the check prints the time until each app has got its first answer. Uses the hub,
its surroundings and the CLI of check_versions.py. Prints the outcome, and ends with 1 when something else
happens.
"""

import sys
import time
from collections.abc import Callable
from pathlib import Path

from check_versions import THE_NOTE, WORKS
from check_versions import Answer, App, Computer, Connector, Database, Failure, Program, Report, Stage
from check_versions import expect, expect_call, run, set_up_encryption

# Two heartbeats of the service, which come every 25 seconds, and a little more.
BESIDE = 60.0
# After a regular end the hub knows at once that nobody serves, and tells the service at its next heartbeat.
AFTER_THE_END = 60.0
# Without a word, the hub waits until the computer counts as offline, which is after 90 seconds.
AFTER_SILENCE = 150.0


def connections(program: Program) -> int:
    return program.text.count("online -> ")


def servers(program: Program) -> int:
    """How many MCP servers this program runs."""
    tasks = Path(f"/proc/{program.id}/task").glob("*/children")
    return sum(len(task.read_text().split()) for task in tasks)


def first_answers(apps: dict[str, Callable[[], Answer]], since: float, seconds: float) -> None:
    """Each app asks until it gets the note, and has it in time. It is not started again."""
    for what, ask in apps.items():
        last: object = None
        while True:
            waited = time.monotonic() - since
            expect(waited < seconds, f"{what} got no answer for {waited:.1f} s, at last: {last}")
            try:
                last = ask()
            except (Failure, OSError) as error:
                last = error
            if last == THE_NOTE:
                break
            time.sleep(1)
        # The app may have asked in time, and the answer came too late.
        waited = time.monotonic() - since
        expect(waited <= seconds, f"{what} got its first answer only after {waited:.1f} s, and {seconds:.0f} s are allowed.")
        print(f"  {what}: the first answer {waited:.1f} s after that, of {seconds:.0f} s allowed", flush=True)


def check(stage: Stage, checkout: Path, report: Report) -> None:
    publisher, person = Computer("publisher", checkout, stage), Computer("app", checkout, stage)
    publisher.sign_in()
    publisher.add("diary", "--encrypted-only")
    publisher.add("notes")
    service = publisher.start("service", "run")
    service.says("ack: 'notes'")
    code, text = set_up_encryption(stage, person, "diary")
    expect(code == 0, f"The setup ended with {code}:\n{text}")
    app = App(stage.owner)

    with person.connect("diary") as connector:
        def both_answer(since: float, seconds: float) -> None:
            first_answers({"the app at the hub": lambda: use_notes(app), "`korat connect`": connector.read_note}, since, seconds)

        def used() -> None:
            expect_call(connector.read_note())
            expect_call(app.ask_and_use("notes"))
            expect(servers(service) == 2, f"The service runs {servers(service)} servers.")
        report.check(WORKS, "both apps use the service", used)

        ups: list[Program] = []

        def beside() -> None:
            started = time.monotonic()
            ups.append(publisher.publish("diary", "notes"))
            both_answer(started, AFTER_THE_END)
            while time.monotonic() - started < BESIDE:
                expect_call(connector.read_note())
                expect_call(use_notes(app))
                time.sleep(2)
            expect((connections(service), connections(ups[-1])) == (1, 1), "One of the two has connected again.")
            expect(servers(ups[-1]) == 2, f"`korat up` runs {servers(ups[-1])} servers.")
            expect(servers(service) == 0, f"The service still runs {servers(service)} servers.")
        report.check(WORKS, f"`korat up` serves both for {BESIDE:.0f} s, and the service waits", beside)

        def ended() -> None:
            ups[-1].stop()
            both_answer(time.monotonic(), AFTER_THE_END)
            expect(connections(service) == 2, f"The service has connected {connections(service)} times.")
        report.check(WORKS, "`korat up` ends: the service serves the same apps", ended)

        def silent() -> None:
            started = time.monotonic()
            ups.append(publisher.publish("diary", "notes"))
            both_answer(started, AFTER_THE_END)
            ups[-1].pause()
            both_answer(time.monotonic(), AFTER_SILENCE)
            expect(connections(service) == 3, f"The service has connected {connections(service)} times.")
        report.check(WORKS, "`korat up` stops without a word: the service serves the same apps", silent)

        def goes_on() -> None:
            ups[-1].kill()
            time.sleep(3)
            expect_call(connector.read_note())
            expect_call(use_notes(app))
            expect(connections(service) == 3, "The service has connected again.")
        report.check(WORKS, "the hub notices the end of that `korat up`: the sessions go on", goes_on)


def use_notes(app: App) -> Answer:
    return app.use("notes__read_note", {"id": "7"})


def main() -> int:
    if len(sys.argv) != 2:
        print(__doc__, file=sys.stderr)
        return 2
    checkout = Path(sys.argv[1]).resolve()

    def checks(database: Database, directory: Path, report: Report) -> None:
        with Stage(checkout, database, directory / "beside") as stage:
            check(stage, checkout, report)
    return run(checks)


if __name__ == "__main__":
    sys.exit(main())
