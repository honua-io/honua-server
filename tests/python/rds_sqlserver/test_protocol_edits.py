import unittest
from unittest.mock import patch

import protocol_edits


class WfsTests(unittest.TestCase):
    def test_transaction_summary_can_omit_zero_counts(self):
        body = b"""<wfs:TransactionResponse xmlns:wfs="http://www.opengis.net/wfs/2.0">
          <wfs:TransactionSummary><wfs:totalInserted>1</wfs:totalInserted></wfs:TransactionSummary>
        </wfs:TransactionResponse>"""
        with patch.dict("os.environ", HONUA_RDS_WFS_TYPE="sites", HONUA_RDS_EDIT_CANARY="canary"), \
                patch.object(protocol_edits, "request", return_value=(200, body)):
            self.assertTrue(protocol_edits.wfs([("create", None, {"name": "one"})]))
            self.assertFalse(protocol_edits.wfs([("update", 1, {"name": "two"})]))
