import unittest

from private_fixture import denies_other_endpoints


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
