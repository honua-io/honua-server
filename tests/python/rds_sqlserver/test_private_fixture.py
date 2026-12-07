import unittest

from private_fixture import denies_other_endpoints, select_regional_endpoint_dns


class PolicyTests(unittest.TestCase):
    def test_requires_unconditional_deny_outside_exact_endpoint(self):
        statement = {"Principal": "*", "Effect": "Deny", "Action": ["secretsmanager:GetSecretValue"],
                     "Resource": "*", "Condition": {"StringNotEquals": {"aws:SourceVpce": "vpce-test"}}}
        def matches(**updates):
            return denies_other_endpoints({"Statement": [{**statement, **updates}]}, "vpce-test", "test-secret")
        self.assertTrue(matches())
        self.assertFalse(matches(Effect="Allow"))
        self.assertFalse(matches(Resource="another-secret"))
        self.assertFalse(matches(Principal={"AWS": "arn:example"}))
        self.assertFalse(matches(Action=["secretsmanager:GetResourcePolicy"]))
        self.assertFalse(matches(Condition={"StringNotEquals": {"aws:SourceVpce": "vpce-other"}}))
        self.assertFalse(matches(Condition={"StringNotEquals": {"aws:SourceVpce": "vpce-test"},
                                           "StringEquals": {"aws:PrincipalTag/Applicable": "sometimes"}}))

    def test_select_regional_endpoint_dns_ignores_zonal_entries(self):
        entries = [
            {"DnsName": "vpce-test-abc123.us-east-1a.secretsmanager.us-east-1.vpce.amazonaws.com"},
            {"DnsName": "vpce-test-abc123.secretsmanager.us-east-1.vpce.amazonaws.com"},
        ]
        self.assertEqual(
            select_regional_endpoint_dns(entries, "vpce-test", "us-east-1"),
            "vpce-test-abc123.secretsmanager.us-east-1.vpce.amazonaws.com",
        )
        self.assertIsNone(select_regional_endpoint_dns(entries[:1], "vpce-test", "us-east-1"))
