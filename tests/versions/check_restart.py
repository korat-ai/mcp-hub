"""Ends a hub while a publisher and an app are connected, and starts it again with the same database.

    python3 tests/versions/check_restart.py <checkout>

Uses the hub, its surroundings and the CLI of check_versions.py, with one version and an app that
requires encryption. The app keeps the same `korat connect` through everything: MCP apps rarely
start a server a second time. Prints the outcome, and ends with 1 when something else happens.
"""

import sys
import time
from collections.abc import Callable
from pathlib import Path

from check_versions import PROTOCOL_ERROR, REFUSED, THE_NOTE, WORKS
from check_versions import Answer, Computer, Connector, Database, Report, Stage
from check_versions import expect, expect_call, run, set_up_encryption, wait_for

# MCP SDKs give up on a request after a minute. The error has to come before that, to be seen.
APP_WAITS = 60.0
# Both the publisher and the app wait for up to 30 seconds between two attempts. The app may be the
# first to return, and then needs one more.
RETURN = 90.0


def by_itself(stage: Stage) -> None:
    """The hub is asked to stop, and does."""
    stage.running.stop(45)
    expect(stage.running.exit_code == 0, f"The hub ended with {stage.running.exit_code}.")


def abruptly(stage: Stage) -> None:
    """The hub is gone at once, as when its machine fails."""
    stage.running.kill()


def is_error(answer: Answer, *reasons: str) -> bool:
    """`korat connect` answers for the hub with an error of the protocol. The server never sends one."""
    return answer.kind == PROTOCOL_ERROR and any(reason in answer.text for reason in reasons)


def check(stage: Stage, checkout: Path, end_hub: Callable[[Stage], None], report: Report) -> None:
    publisher, app = Computer("publisher", checkout, stage), Computer("app", checkout, stage)
    publisher.sign_in()
    publisher.add("diary", "--encrypted-only")
    up = publisher.publish("diary")
    code, text = set_up_encryption(stage, app, "diary")
    expect(code == 0, f"The setup ended with {code}:\n{text}")

    def times_published() -> int:
        return up.text.count("published: 'diary'")

    def restart_hub() -> None:
        end_hub(stage)
        stage.start_hub()

    def ask_until(connector: Connector, what: str, arrived: Callable[[Answer], bool]) -> None:
        """Asks again after every error of the protocol, as a person would. Any other answer has to be right."""
        def attempt() -> bool | None:
            answer = connector.read_note(APP_WAITS)
            if arrived(answer):
                return True
            expect(answer.kind == PROTOCOL_ERROR, f"The app got {answer}.")
            time.sleep(1)
            return None
        wait_for(what, attempt, RETURN)

    def ask_until_it_works(connector: Connector) -> None:
        ask_until(connector, "the note in the app", lambda answer: answer == THE_NOTE)

    with app.connect("diary") as connector:
        expect_call(connector.read_note())
        [approval], renewals, profile = stage.owner.approvals(), stage.provider.renewals, app.profile
        # The setup only agrees on a key. The server starts with the first session that is used.
        expect(publisher.events("diary") == ["started", "called"], f"{publisher.events('diary')}")

        def away() -> None:
            under_way = connector.ask_for_note(seconds=600)
            wait_for("the request at the server", lambda: publisher.events("diary")[2:] == ["called"] or None)
            end_hub(stage)
            answer = connector.answer(under_way, 5)
            expect(is_error(answer, "The connection to the hub was lost"), f"The request under way got {answer}.")
            for seconds in (APP_WAITS, 5):  # the first one waits in case the hub returns, the next does not
                answer = connector.read_note(seconds)
                expect(is_error(answer, "Cannot reach the hub", "The connection to the hub was lost"), f"The app got {answer}.")
        report.check(WORKS, "without the hub, the app gets an error that says so", away)

        def back() -> None:
            stage.start_hub()
            ask_until_it_works(connector)
            events = publisher.events("diary")
            expect(events[3:] == ["started", "called"], f"A request was repeated: {events}")
            expect(stage.owner.approvals() == [approval] and not stage.owner.get("/api/access-requests"),
                   "The owner had to approve again.")
            expect(stage.provider.renewals == renewals and app.profile == profile, "Somebody had to sign in again.")
        report.check(WORKS, "the hub is back: the same tool answers, nobody signed in or approved anything", back)

        def withdrawn() -> None:
            published = times_published()
            connector.pause()  # as on a computer that sleeps, so that the owner is faster
            restart_hub()
            wait_for("the publisher", lambda: times_published() > published or None, RETURN)
            stage.owner.withdraw(approval)
            events = publisher.events("diary")
            connector.resume()
            ask_until(connector, "the refusal in the app",
                      lambda answer: is_error(answer, "The owner of the Space has to allow 'checker' to use 'diary'"))
            expect(publisher.events("diary") == events, "The app reached the server.")
        report.check(REFUSED, "the approval is withdrawn before the app is back: nothing reaches the server", withdrawn)

        def approved_again() -> None:
            events = publisher.events("diary")
            wait_for("a new request", lambda: stage.owner.approve_pending("diary") or None)
            ask_until_it_works(connector)
            expect(publisher.events("diary") == [*events, "started", "called"], f"{publisher.events('diary')}")
        report.check(WORKS, "after a new approval the same app calls the tool", approved_again)


def main() -> int:
    if len(sys.argv) != 2:
        print(__doc__, file=sys.stderr)
        return 2
    checkout = Path(sys.argv[1]).resolve()

    def checks(database: Database, directory: Path, report: Report) -> None:
        for name, end_hub in (("ordinary", by_itself), ("abrupt", abruptly)):
            print(f"An {name} end of the hub", flush=True)
            with Stage(checkout, database, directory / f"{name}_end") as stage:
                check(stage, checkout, end_hub, report)
    return run(checks)


if __name__ == "__main__":
    sys.exit(main())
