import unittest
from unittest import mock

import check_service_and_up as check
from check_versions import THE_NOTE, Answer, Failure


class Clock:
    """The seconds since `korat up` has ended. They pass only while an app sleeps or waits for its answer."""

    def __init__(self, now: float) -> None:
        self.now = now

    def monotonic(self) -> float:
        return self.now

    def sleep(self, seconds: float) -> None:
        self.now += seconds


class FirstAnswersTests(unittest.TestCase):
    def ask(self, asked_at: float, answered_at: float, limit: float, *, second_app: bool = False,
            first: object = THE_NOTE) -> int:
        """Returns how often the slow app has asked."""
        clock, times = Clock(asked_at), 0

        def slow() -> Answer:
            nonlocal times
            times += 1
            clock.now = max(clock.now, answered_at)
            return THE_NOTE if times > 1 else first

        apps = {"the first app": lambda: THE_NOTE, "the slow app": slow} if second_app else {"the slow app": slow}
        with mock.patch.object(check, "time", clock), mock.patch("builtins.print"):
            check.first_answers(apps, 0.0, limit)
        return times

    def test_an_answer_in_time_is_accepted(self) -> None:
        for limit in check.AFTER_THE_END, check.AFTER_SILENCE:
            for second_app in False, True:
                with self.subTest(limit=limit, second_app=second_app):
                    self.assertEqual(1, self.ask(limit - 1, limit, limit, second_app=second_app))

    def test_an_answer_after_the_limit_is_refused_although_the_app_has_asked_before_it(self) -> None:
        for asked_at, answered_at, limit in (59.9, 61.0, check.AFTER_THE_END), (149.5, 151.0, check.AFTER_SILENCE):
            for second_app in False, True:
                with self.subTest(limit=limit, second_app=second_app), \
                        self.assertRaisesRegex(Failure, f"the slow app got its first answer only after {answered_at}"):
                    self.ask(asked_at, answered_at, limit, second_app=second_app)

    def test_an_app_asks_again_until_the_limit(self) -> None:
        self.assertEqual(2, self.ask(10, 10, check.AFTER_THE_END, first="offline"))
        with self.assertRaisesRegex(Failure, "the slow app got no answer for 60.5 s, at last: offline"):
            self.ask(59.5, 59.5, check.AFTER_THE_END, first="offline")


if __name__ == "__main__":
    unittest.main()
