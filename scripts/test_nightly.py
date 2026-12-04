import unittest
from unittest.mock import patch

import nightly
import package


class NightlyTests(unittest.TestCase):
    def test_changed_sources_once_per_day(self):
        previous = {"sha": "old", "published": "2026-12-03"}
        self.assertTrue(nightly.should_build("new", previous, "2026-12-04"))
        self.assertFalse(nightly.should_build("old", previous, "2026-12-04"))
        self.assertFalse(nightly.should_build("new", previous, "2026-12-03"))
        self.assertTrue(nightly.should_build("first", None, "2026-12-04"))

    def test_version_bounds(self):
        with patch.dict("os.environ", {}, clear=True):
            base = package.version()
        with patch.dict("os.environ", {"MEGAPROXY_NIGHTLY_VERSION": base + ".42"}):
            self.assertEqual(package.version(), base + ".42")
        for revision in ("0", "65536", "01", "-1", "1.2"):
            with patch.dict("os.environ", {"MEGAPROXY_NIGHTLY_VERSION": base + "." + revision}):
                with self.assertRaises(ValueError):
                    package.version()


if __name__ == "__main__":
    unittest.main()
