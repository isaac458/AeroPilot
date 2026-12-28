import unittest
from agent import blockbench_mcp as bb


class V17(unittest.TestCase):
    def test_cone_and_fins_face_outwards(self):
        for name, args in (("add_cone", {"base_y": 24, "diameter": 8, "height": 10}),
                           ("add_fins", {"base_y": 0, "body_radius": 4, "span": 5, "height": 8})):
            _, sent = bb.shape_call(name, args)
            mesh = sent["elements"][0]
            v = mesh["vertices"]
            middle = [sum(p[i] for p in v) / len(v) for i in range(3)]
            for face in mesh["faces"]:
                a, b, c = (v[i] for i in face[:3])
                u, w = [b[i] - a[i] for i in range(3)], [c[i] - a[i] for i in range(3)]
                n = [u[1]*w[2]-u[2]*w[1], u[2]*w[0]-u[0]*w[2], u[0]*w[1]-u[1]*w[0]]
                self.assertGreater(sum(n[i] * (a[i] - middle[i]) for i in range(3)), 0, (name, face))
