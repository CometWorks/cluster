"""sources.xml round trips through the cluster CLI (SE-2573). Offline, no Magnetar."""

from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET

import magnetar_config as config

# What Magnetar writes on a host whose warm-up node never reached the hub: LastCheck is nil.
MAGNETAR_SOURCES = """<?xml version="1.0" encoding="utf-8"?>
<SourcesConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <ShowWarning>false</ShowWarning>
  <MaxSourceAge>8760</MaxSourceAge>
  <LocalHubSources />
  <RemoteHubSources>
    <RemoteHub>
      <Name>Magnetar Hub</Name>
      <LastCheck xsi:nil="true" />
    </RemoteHub>
  </RemoteHubSources>
</SourcesConfig>
"""


class SourcesXmlRoundTripTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.path = Path(temp.name) / "Sources" / "sources.xml"
        self.path.parent.mkdir()

    def round_trip(self, times: int = 2) -> str:
        for _ in range(times):
            config._write_xml(config._load_sources(self.path), self.path)
        return self.path.read_text()

    def test_xsi_nil_survives_repeated_round_trips(self):
        self.path.write_text(MAGNETAR_SOURCES)
        text = self.round_trip()
        self.assertEqual(text.count("xmlns:xsi="), 1, text)
        self.assertEqual(text.count("xmlns:xsd="), 1, text)
        last_check = (
            ET.parse(self.path).getroot().find("RemoteHubSources/RemoteHub/LastCheck")
        )
        self.assertEqual(
            last_check.get("{http://www.w3.org/2001/XMLSchema-instance}nil"), "true"
        )
        self.assertIn('<LastCheck xsi:nil="true" />', text)

    def test_new_file_keeps_both_declarations(self):
        text = self.round_trip()
        self.assertEqual(text.count("xmlns:xsi="), 1, text)
        self.assertEqual(text.count("xmlns:xsd="), 1, text)


if __name__ == "__main__":
    unittest.main()
