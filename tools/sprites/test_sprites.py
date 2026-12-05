"""Self-checks for the sprite tooling.

Run from the repo root:  tools\\sprites\\.venv\\Scripts\\python -m unittest discover -s tools\\sprites -v
"""
import json
import tempfile
import unittest
from pathlib import Path

from PIL import Image

import build_atlas as ba

BLANK = ["." * ba.W] * ba.H


def anims_for(frame):
    return {name: {"loop": loop, "frames": [{"frame": frame, "ms": 100}]} for name, loop in ba.REQUIRED.items()}


class BuildAtlasTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.src, self.out = Path(tmp.name) / "src", Path(tmp.name) / "out"
        self.src.mkdir()

    def write(self, text, anims=None, name="set.txt"):
        (self.src / name).write_text(text, encoding="utf-8")
        (self.src / "animations.json").write_text(json.dumps(anims or anims_for("a")), encoding="utf-8")

    def errors(self):
        with self.assertRaises(ba.SpriteError) as cm:
            ba.build(self.src, self.out)
        self.assertFalse(self.out.exists(), "nothing may be written when validation fails")
        return str(cm.exception)

    def test_build_round_trip(self):
        rows = list(BLANK)
        rows[0] = "01234567" + "." * 24
        rows[23] = "." * 31 + "7"
        self.write("# comment\n= frame a\n" + "\n".join(rows) + "\n\n= frame b\n" + "\n".join(BLANK) + "\n")
        doc = ba.build(self.src, self.out)
        self.assertEqual(doc["frames"]["b"], {"x": 33, "y": 0, "w": 32, "h": 24})
        saved = json.loads((self.out / "atlas.json").read_text(encoding="utf-8"))
        self.assertEqual(saved, doc)
        self.assertEqual(saved["animations"], anims_for("a"))
        im = Image.open(self.out / "atlas.png")
        self.assertEqual((im.mode, im.size), ("RGBA", (65, 24)))
        for x, ch in enumerate("01234567"):
            self.assertEqual(im.getpixel((x, 0)), ba.PALETTE[ch])
        self.assertEqual(im.getpixel((31, 23)), ba.PALETTE["7"])
        self.assertEqual({p[3] for p in im.get_flattened_data()}, {0, 255})

    def test_errors_name_file_frame_row_and_column(self):
        rows = list(BLANK)
        rows[4] = "." * 6 + "x" + "." * 25
        rows[9] = "." * 31
        self.write("= frame a\n" + "\n".join(rows) + "\n= frame b\n" + "\n".join(BLANK[:20]) + "\n")
        (self.src / "other.txt").write_text("= frame a\n" + "\n".join(BLANK) + "\n", encoding="utf-8")
        err = self.errors()
        self.assertIn("set.txt:6: frame 'a' row 5 col 7: invalid char 'x'", err)
        self.assertIn("set.txt:11: frame 'a' row 10 col 32: row has 31 chars, expected 32", err)
        self.assertIn("frame 'b' row 21 col 1: missing row", err)
        self.assertIn("frame 'a' already defined", err)

    def test_animation_rules(self):
        anims = anims_for("a")
        anims["head_idle"]["loop"] = False
        anims["to_head"]["frames"][0]["ms"] = 83
        anims["to_finger"]["frames"][0]["frame"] = "nope"
        del anims["head_nose"]
        self.write("= frame a\n" + "\n".join(BLANK) + "\n", anims)
        err = self.errors()
        for expected in ("missing required animation 'head_nose'", "'head_idle': loop must be true",
                         "ms must be an integer >= 84", "unknown frame 'nope'"):
            self.assertIn(expected, err)

    def test_project_sprites_validate(self):
        ba.load_animations(ba.DEFAULT_SRC, ba.load_frames(ba.DEFAULT_SRC))


if __name__ == "__main__":
    unittest.main()
