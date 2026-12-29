"""Ends a hub while a publisher and an app are connected, and starts it again with the same database.

    python3 tests/versions/check_restart.py <checkout>

Uses the hub, its surroundings and the CLI of check_versions.py, with one version and an app that
requires encryption. The app keeps the same `korat connect` through everything: MCP apps rarely
start a server a second time. At last an app at the hub's own endpoint waits for two servers when the
hub is asked to stop. Prints the outcome, and ends with 1 when something else happens.
"""

import sys
import time
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path

from check_versions import PROTOCOL_ERROR, REFUSED, WORKS
from check_versions import Answer, App, Computer, Connector, Database, Report, Stage
from check_versions import expect, expect_call, run, set_up_encryption, wait_for
from surroundings import RemoteServer

# `korat connect` keeps a request for 20 seconds in case the hub returns. MCP SDKs give up after a minute.
APP_WAITS = 25.0
# As soon as everything is there again, the next request works. The connector lets three seconds pass
# between two attempts, and the server has to start.
SOON = 10.0
# The publisher waits for up to 30 seconds between two attempts, and one of them can just miss the hub.
RETURN = 90.0


def by_itself(stage: Stage) -> None:
    """The hub is asked to stop, and does. After ten seconds Docker would kill it."""
    stage.running.stop(5)
    expect(stage.running.exit_code == 0, f"The hub ended with {stage.running.exit_code}.")


def abruptly(stage: Stage) -> None:
    """The hub is gone at once, as when its machine fails."""
    stage.running.kill()


def statuses(stage: Stage) -> dict[str, str]:
    return {session["id"]["value"]: session["status"] for session in stage.owner.get("/api/sessions")}


def active_sessions(stage: Stage, count: int) -> list[str]:
    active = [session for session, status in statuses(stage).items() if status == "Active"]
    expect(len(active) == count, f"{len(active)} sessions are active instead of {count}.")
    return active


def expect_closed(stage: Stage, sessions: list[str]) -> None:
    """The hub wrote their end before it stopped, so the console does not list them as active."""
    now = statuses(stage)
    expect(all(now[session] == "Closed" for session in sessions), f"{sessions} in {now}")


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

    with app.connect("diary") as connector:
        expect_call(connector.read_note())
        [approval], renewals, profile = stage.owner.approvals(), stage.provider.renewals, app.profile
        in_use = active_sessions(stage, 1)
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
            published = times_published()
            up.pause()  # the computer with the server returns later than the hub
            try:
                stage.start_hub()
                if end_hub is by_itself:
                    expect_closed(stage, in_use)
                answer = connector.read_note(APP_WAITS)
                expect(answer.kind == PROTOCOL_ERROR and "Cannot reach the hub" not in answer.text,
                       f"Without the publisher, the app got {answer}.")
            finally:
                up.resume()
            wait_for("the publisher", lambda: times_published() > published or None, RETURN)
            expect_call(connector.read_note(SOON))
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
            expect_call(connector.read_note(SOON))
            expect(publisher.events("diary") == [*events, "started", "called"], f"{publisher.events('diary')}")
        report.check(WORKS, "after a new approval the same app calls the tool", approved_again)


def check_open_answers(stage: Stage, checkout: Path, report: Report) -> None:
    """An app that uses the hub's own endpoint. Its sessions end in the hub, whose answers can take long."""
    publisher = Computer("publisher", checkout, stage)
    publisher.sign_in()
    publisher.add("notes")
    up = publisher.publish("notes")
    with closing(RemoteServer(stage.certificate)) as remote, ThreadPoolExecutor() as at_once:
        stage.owner.add_remote_server("archive", remote.address)
        app, idle = App(stage.owner), App(stage.owner)
        in_use: list[str] = []

        def used() -> None:
            for server in ("notes", "archive"):
                expect_call(app.ask_and_use(server))
            expect_call(idle.ask_and_use("archive"))
            in_use.extend(active_sessions(stage, 3))
        report.check(WORKS, "apps at the hub's own endpoint use a server of a computer and a remote one", used)

        def stopped() -> None:
            events = app.open_events()
            remote.answers.clear()
            waiting = [at_once.submit(app.use, "notes__read_note", {"id": "7", "seconds": 600})]
            wait_for("the call at the computer", lambda: publisher.events("notes")[2:] == ["called"] or None)
            waiting.append(at_once.submit(app.use, "archive__read_note", {"id": "7"}))
            wait_for("the call at the remote server", lambda: remote.calls == 3 or None)
            by_itself(stage)
            for call in waiting:
                expect("503" in str(call.exception(5)), f"The call under way got {call}.")
            events.read()  # returns when the hub has ended it
        report.check(WORKS, "one waits for both and listens for changes, one is idle: the hub ends that and stops", stopped)

        def back() -> None:
            stage.start_hub()
            expect_closed(stage, in_use)
            remote.answers.set()
            wait_for("the publisher", lambda: up.text.count("published: 'notes'") == 2 or None, RETURN)
            app.start_session()
            for server in ("notes", "archive"):
                expect_call(app.use(f"{server}__read_note", {"id": "7"}))
            events = publisher.events("notes")
            expect(events[3:] == ["started", "called"] and remote.calls == 4,
                   f"A request was repeated: {events}, {remote.calls} calls of the remote server")
        report.check(WORKS, "the hub is back: the earlier sessions are closed, a new one reaches both", back)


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
        print("An ordinary end with open answers of the hub", flush=True)
        with Stage(checkout, database, directory / "open_answers") as stage:
            check_open_answers(stage, checkout, report)
    return run(checks)


if __name__ == "__main__":
    sys.exit(main())
