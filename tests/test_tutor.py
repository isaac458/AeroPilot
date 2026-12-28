import threading
import unittest

from agent import tutor


class TutorTest(unittest.TestCase):
    def test_only_questions_start_a_lesson(self):
        for said in ("كيف أقص فيديو في CapCut؟", "علمني أسوي مجلد", "وين إعدادات الصوت", "how do I crop",
                     "واش يسوي زر التحليل؟ تحرير", "كيفاش نحفظ الملف",
                     "اشرح لي شو يسوي زر العرض.", "اشرح لي واش يسوي زر التحرير؟", "بيساوي زر العرض",
                     "وايش يسوي شو يسوي زر التحرير؟",
                     "أوكيه، كيف أغير الخط؟", "طيب وين الإعدادات", "ok, how do I crop"):
            self.assertTrue(tutor.wants_lesson(said), said)
        for said in ("افتح كروم", "ورجيني سطح المكتب", "اغلق", "سوي مجلد"):
            self.assertFalse(tutor.wants_lesson(said), said)

    def test_a_name_alone_opens_it(self):
        from agent import quick_commands as q
        for said in ("المفكرة", "نوت", "الحاسبة"):
            self.assertEqual(q.match(said)[0], "app", said)

    def test_steps_follow_the_users_clicks(self):
        replies = iter(['{"instruction":"اضغط هنا","label":"ملف","box_2d":[0,0,100,200]}',
                        '{"instruction":"تم","done":true}'])
        shown, waited = [], []
        done = tutor.teach("كيف", lambda contents: next(replies),
                           lambda kind, **data: shown.append(data), threading.Event(),
                           look=lambda: (b"x", (0, 0, 2000, 1000)),
                           wait=lambda box, drag, cancel, inbox: waited.append(box) or "next")
        self.assertTrue(done)
        self.assertEqual(waited, [(0, 0, 400, 100)])
        mark = shown[1]["items"][0]  # ui/live_window.py reads these names
        self.assertEqual([mark[k] for k in ("x", "y", "x2", "y2")], [0, 0, 400, 100])
        self.assertEqual(shown[-1]["answer"], "تم")

    def test_messages_reach_the_lesson(self):
        self.assertFalse(tutor.say("التالي"))  # no lesson running
        replies = iter(['{"instruction":"a","shape":"arrow","box_2d":[0,0,100,100]}'] * 2
                       + ['{"instruction":"end","done":true}'])
        prompts, shown = [], []
        said = iter(["ما فهمت", "امسح", "التالي"])

        def think(contents):
            prompts.append(contents[0]["parts"][0]["text"])
            return next(replies)

        def wait(box, drag, cancel, inbox):
            self.assertTrue(tutor.say(next(said)))
            return inbox.get_nowait()

        cancel = threading.Event()
        cancel.wait = lambda seconds: False
        self.assertTrue(tutor.teach("كيف", think, lambda kind, **d: shown.append(d), cancel,
                                    look=lambda: (b"x", (0, 0, 1000, 1000)), wait=wait))
        self.assertIn("ما فهمت", prompts[1])
        self.assertIn("['a']", prompts[2])
        self.assertEqual(shown[1]["items"][0]["style"], "arrow")
        self.assertFalse(tutor.say("التالي"))

    def test_a_listed_control_replaces_the_estimate(self):
        controls = [{"name": "Edit", "type": "MenuItem", "rect": (10, 20, 30, 40)}]
        for element, expected in ((1, (10, 20, 30, 40)), (7, (0, 0, 100, 100)), (None, (0, 0, 100, 100))):
            replies = iter(['{"instruction":"a","box_2d":[0,0,100,100],"element":%s}'
                            % ("null" if element is None else element),
                            '{"instruction":"end","done":true}'])
            waited, prompts = [], []

            def think(contents):
                prompts.append(contents[0]["parts"][0]["text"])
                return next(replies)

            cancel = threading.Event()
            cancel.wait = lambda seconds: False
            tutor.teach("how", think, lambda kind, **d: None, cancel,
                        look=lambda: (b"x", (0, 0, 1000, 1000)),
                        wait=lambda box, drag, c, inbox: waited.append(box) or "next",
                        find=lambda rect: ("Notepad", controls))
            self.assertEqual(waited, [expected])
            self.assertIn("1. MenuItem: Edit", prompts[0])


if __name__ == "__main__":
    unittest.main()
