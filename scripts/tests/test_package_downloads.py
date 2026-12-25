import importlib.util
from pathlib import Path
import sys
import unittest
import urllib.request

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
spec = importlib.util.spec_from_file_location('package_downloads',
    Path(__file__).resolve().parents[1] / 'fetch-dependency-licences.py')
fetch = importlib.util.module_from_spec(spec)
spec.loader.exec_module(fetch)


class PackageRedirectTests(unittest.TestCase):
    def test_every_redirect_must_use_https_on_a_reviewed_host(self):
        handler = fetch.PackageRedirectHandler()
        request = urllib.request.Request('https://nuget.pkg.github.com/example/package')
        request.add_unredirected_header('Authorization', 'synthetic-test-value')
        redirected = handler.redirect_request(request, None, 302, 'Found', {},
            'https://pkg-nuget.githubusercontent.com/example/package')
        self.assertIsNone(redirected.get_header('Authorization'))
        for url in ('http://pkg-nuget.githubusercontent.com/package',
                    'https://example.net/package', 'file:///tmp/package',
                    'https://raw.githubusercontent.com.example.net/package',
                    'https://user@raw.githubusercontent.com/package',
                    'https://raw.githubusercontent.com:8080/package'):
            with self.subTest(url=url), self.assertRaises(ValueError):
                handler.redirect_request(request, None, 302, 'Found', {}, url)

    def test_package_storage_is_only_allowed_from_github_packages(self):
        handler = fetch.PackageRedirectHandler()
        storage = 'https://nugetregistryv2prod.blob.core.windows.net/packages/example?sig=synthetic'
        request = urllib.request.Request('https://nuget.pkg.github.com/example/package')
        request.add_unredirected_header('Authorization', 'synthetic-test-value')
        redirected = handler.redirect_request(request, None, 302, 'Found', {}, storage)
        self.assertEqual(redirected.full_url, storage)
        self.assertIsNone(redirected.get_header('Authorization'))
        for origin, url in (
                ('https://api.nuget.org/package', storage),
                ('https://raw.githubusercontent.com/example/LICENSE', storage),
                (request.full_url, storage.replace('https:', 'http:')),
                (request.full_url, storage.replace('.net/', '.net:8080/')),
                (request.full_url, 'https://example.blob.core.windows.net/package'),
                (request.full_url, 'https://nugetregistryv2prod.blob.core.windows.net.example.net/package')):
            with self.subTest(origin=origin, url=url), self.assertRaises(ValueError):
                handler.redirect_request(urllib.request.Request(origin), None, 302, 'Found', {}, url)

    def test_storage_hosts_are_only_allowed_on_redirect(self):
        for url in ('https://pkg-nuget.githubusercontent.com/package',
                    'https://nugetregistryv2prod.blob.core.windows.net/package'):
            with self.subTest(url=url), self.assertRaises(ValueError):
                fetch.validate_download_url(url)
        fetch.validate_download_url('https://raw.githubusercontent.com/example/project/revision/LICENSE')
