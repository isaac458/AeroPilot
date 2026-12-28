"""AeroPilot startup animation. Preview: python splash.py"""
import math
import random

from PySide6.QtCore import Qt, QElapsedTimer, QPointF, QTimer, Signal
from PySide6.QtGui import QColor, QPainter, QPen, QPolygonF
from PySide6.QtWidgets import QApplication, QWidget

LENGTH = 3.4  # seconds
ARROW = [(0, -70), (62, 62), (0, 31), (-62, 62)]
# Thin geometric letters on a 16x24 grid, so no system font is needed.
O = [(8 + 8 * math.sin(i * math.pi / 16), 12 - 12 * math.cos(i * math.pi / 16)) for i in range(33)]
BOWL = [(0, 24), (0, 0), (10, 0), (15, 2), (16, 6), (15, 10), (10, 12), (0, 12)]
LETTERS = {
    "A": [[(0, 24), (8, 0), (16, 24)]],
    "E": [[(14, 0), (0, 0), (0, 24), (14, 24)], [(0, 12), (12, 12)]],
    "R": [BOWL, [(8, 12), (16, 24)]],
    "O": [O], "P": [BOWL], "I": [[(8, 0), (8, 24)]],
    "L": [[(0, 0), (0, 24), (14, 24)]],
    "T": [[(0, 0), (16, 0)], [(8, 0), (8, 24)]],
}


def ease(t, start, end):
    x = min(max((t - start) / (end - start), 0.0), 1.0)
    return x * x * x * (x * (x * 6 - 15) + 10)


def particles():
    rng = random.Random(7)
    points = []
    while len(points) < 420:
        x, y = rng.uniform(-62, 62), rng.uniform(-70, 62)
        # inside the arrow: within the outer edges and above the notch
        if abs(x) <= (y + 70) * 62 / 132 and y <= 31 + abs(x) / 2:
            points.append((x, y, rng.uniform(0, 6.283), rng.uniform(220, 560), rng.uniform(0, .5)))
    return points


DOTS = particles()


class Splash(QWidget):
    finished = Signal()

    def __init__(self, reduce_motion=False):
        super().__init__(None, Qt.FramelessWindowHint | Qt.WindowStaysOnTopHint)
        self.reduce_motion = reduce_motion
        self.duration = 1.0 if reduce_motion else LENGTH
        self.done = False
        self.clock = QElapsedTimer()
        self.timer = QTimer(self)
        self.timer.timeout.connect(self.tick)

    def start(self):
        self.showFullScreen()
        self.clock.start()
        self.timer.start(16)

    def tick(self):
        if self.clock.elapsed() / 1000 >= self.duration:
            self.finish()
        else:
            self.update()

    def finish(self):
        if not self.done:
            self.done = True
            self.timer.stop()
            self.finished.emit()
            self.close()

    def mousePressEvent(self, event):
        self.finish()  # click or any key skips

    def keyPressEvent(self, event):
        self.finish()

    def paintEvent(self, event):
        elapsed = self.clock.elapsed() / 1000
        t = 2.5 if self.reduce_motion else elapsed
        p = QPainter(self)
        p.setRenderHint(QPainter.Antialiasing)
        p.fillRect(self.rect(), QColor("#000000"))
        if self.reduce_motion:
            # Keep the reduced-motion splash brief and still reveal the brand;
            # a fixed final frame made it look like the animation never ran.
            p.setOpacity(ease(elapsed, 0.0, 0.22) * (1 - ease(elapsed, 0.72, 1.0)))
        else:
            p.setOpacity(1 - ease(t, 3.0, LENGTH))
        p.translate(self.width() / 2, self.height() / 2 - 40)
        p.setPen(Qt.NoPen)

        solid = ease(t, 1.6, 2.1)
        for x, y, angle, radius, delay in DOTS:
            k = ease(t, delay, delay + 1.3)
            swirl = angle + 2.5 * (1 - k)
            px = x + math.cos(swirl) * radius * (1 - k)
            py = y + math.sin(swirl) * radius * (1 - k)
            p.setBrush(QColor(255, 255, 255, int(230 * min(t * 2, 1) * (1 - solid))))
            p.drawEllipse(QPointF(px, py), 1.5, 1.5)
        p.setBrush(QColor(255, 255, 255, int(255 * solid)))
        p.drawPolygon(QPolygonF([QPointF(x, y) for x, y in ARROW]))

        left = -(9 * 16 + 8 * 22) / 2
        for i, letter in enumerate("AEROPILOT"):
            k = ease(t, 1.9 + i * .06, 2.3 + i * .06)
            p.setPen(QPen(QColor(255, 255, 255, int(235 * k)), 1.8, Qt.SolidLine, Qt.RoundCap, Qt.RoundJoin))
            for line in LETTERS[letter]:
                p.drawPolyline(QPolygonF([QPointF(left + i * 38 + x, 120 + 10 * (1 - k) + y) for x, y in line]))


if __name__ == "__main__":
    app = QApplication([])
    splash = Splash()
    splash.start()
    app.exec()
