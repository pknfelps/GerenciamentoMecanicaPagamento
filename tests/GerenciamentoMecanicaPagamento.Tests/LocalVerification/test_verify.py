import unittest
from unittest.mock import patch

import verify


class LocalDatabaseEndpointTests(unittest.TestCase):
    def test_accepts_the_docker_loopback_mapping(self):
        with patch.object(verify, 'run', return_value='127.0.0.1:12345'):
            self.assertEqual(verify.docker_endpoint('test-container'), 'http://127.0.0.1:12345')

    def test_rejects_non_loopback_and_invalid_mappings(self):
        mappings = (
            '0.0.0.0:8000', '192.0.2.1:8000', 'example.invalid:8000',
            '127.0.0.1:0', '127.0.0.1:65536', '127.0.0.1:8000/path',
            '127.0.0.1:8000\n0.0.0.0:8000', '127.0.0.1:１２３',
        )
        for mapping in mappings:
            with self.subTest(mapping=mapping), patch.object(verify, 'run', return_value=mapping):
                with self.assertRaises(RuntimeError):
                    verify.docker_endpoint('test-container')


if __name__ == '__main__':
    unittest.main()
