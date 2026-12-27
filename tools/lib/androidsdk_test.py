"""Unit tests for the Android SDK's license gate and its packages: nothing but a person's own answer at a terminal, or a build server naming the text, accepts, a changed text asks again, and nothing is fetched before."""

import hashlib
import io
import os
import tempfile
import unittest
from collections.abc import Callable
from unittest import mock

from lib import androidsdk
from lib import provision
from lib.arch import Arch

_TERMS = "Terms.\n\nBe nice.\n"
_HASH = hashlib.sha256(_TERMS.encode()).hexdigest()


def _manifest(terms: str) -> str:
    return f'<sdk><license id="android-sdk-license" type="text">{terms}</license><license id="other" type="text">Other.</license></sdk>'


class _OwnCache(unittest.TestCase):
    """A user cache and environment of the test's own, and _TERMS for the pinned text."""

    def setUp(self) -> None:
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = temp.name
        self.terms = _TERMS
        for patcher in (mock.patch.object(provision, "user_cache_root", return_value=os.path.join(self.root, "cache")), mock.patch.object(androidsdk, "LICENSE_SHA256", _HASH), mock.patch.object(androidsdk, "_fetch_manifest", side_effect=lambda: _manifest(self.terms)), mock.patch.dict(os.environ), mock.patch("sys.stdout", new_callable=io.StringIO)):
            started = patcher.start()
            self.addCleanup(patcher.stop)
        self.out: io.StringIO = started
        os.environ.pop(androidsdk.ACCEPT_ENV, None)
        os.environ.pop(provision.SCOPE_ENV, None)

    def _session(self, interactive: bool, assume_yes: bool = False, answer: str = "") -> provision.Session:
        ask: Callable[[str], str] = lambda prompt: answer
        return provision.Session(self.root, interactive=interactive, assume_yes=assume_yes, ask=ask)


class Acceptance(_OwnCache):
    def test_a_person_accepts_the_text_they_were_shown(self) -> None:
        self.assertIsNotNone(androidsdk.not_accepted())
        androidsdk.accept(self._session(interactive=True, answer="accept"))
        self.assertIn(_TERMS, self.out.getvalue())
        self.assertIsNone(androidsdk.not_accepted())

    def test_any_other_answer_declines(self) -> None:
        for answer in ("", "y", "yes", "n"):
            with self.assertRaises(provision.Abort):
                androidsdk.accept(self._session(interactive=True, answer=answer))
            self.assertIsNotNone(androidsdk.not_accepted())

    def test_installing_without_asking_accepts_nothing(self) -> None:
        with self.assertRaises(provision.Abort):
            androidsdk.accept(self._session(interactive=False, assume_yes=True, answer="accept"))
        self.assertIsNotNone(androidsdk.not_accepted())

    def test_changed_terms_ask_again(self) -> None:
        androidsdk.accept(self._session(interactive=True, answer="accept"))
        with mock.patch.object(androidsdk, "LICENSE_SHA256", "0" * 64):
            self.assertIsNotNone(androidsdk.not_accepted())

    def test_terms_nobody_has_checked_the_pins_against_are_not_offered(self) -> None:
        self.terms = "Other terms."
        with self.assertRaises(provision.Abort):
            androidsdk.accept(self._session(interactive=True, answer="accept"))
        self.assertIsNotNone(androidsdk.not_accepted())

    def test_a_build_server_names_the_text(self) -> None:
        os.environ[androidsdk.ACCEPT_ENV] = _HASH
        self.assertIsNone(androidsdk.not_accepted())

    def test_a_build_server_naming_another_text_fails(self) -> None:
        os.environ[androidsdk.ACCEPT_ENV] = "1"
        with self.assertRaises(provision.Abort):
            androidsdk.not_accepted()


class Usable(_OwnCache):
    """Whether a machine that can have the packages can run a device, by how the license was accepted there."""

    def setUp(self) -> None:
        super().setUp()
        for patcher in (mock.patch.object(provision, "platform_key", return_value=("linux", Arch.X64)), mock.patch.object(androidsdk, "kvm_usable", side_effect=lambda: self.kvm)):
            patcher.start()
            self.addCleanup(patcher.stop)
        self.kvm = True

    def test_without_kvm_a_persons_machine_goes_without_the_device_and_says_why(self) -> None:
        androidsdk.accept(self._session(interactive=True, answer="accept"))
        self.assertIsNone(androidsdk.unusable())
        self.kvm = False
        self.assertIn(androidsdk.KVM, androidsdk.unusable() or "")

    def test_without_kvm_a_build_server_goes_on_to_be_refused(self) -> None:
        os.environ[androidsdk.ACCEPT_ENV] = _HASH
        self.kvm = False
        self.assertIsNone(androidsdk.unusable())

    def test_the_license_comes_first(self) -> None:
        self.kvm = False
        self.assertEqual(androidsdk.unusable(), androidsdk.not_accepted())


class Packages(_OwnCache):
    def test_nothing_is_fetched_before_the_license_is_accepted(self) -> None:
        with mock.patch.object(provision, "resolve_artifact", side_effect=AssertionError("installed")), self.assertRaises(provision.Abort):
            androidsdk.ensure(self._session(interactive=False, assume_yes=True), androidsdk.DEVICE_PACKAGES)

    @unittest.skipIf(os.name == "nt", "the SDK root is made of symlinks, which Windows refuses an ordinary user")
    def test_a_root_holds_just_the_packages_asked_for_where_the_sdk_has_them(self) -> None:
        os.environ[androidsdk.ACCEPT_ENV] = _HASH

        def resolve(session: provision.Session, artifact: provision.Artifact) -> str:
            return os.path.join(self.root, "installs", artifact.name)

        for package in androidsdk.DEVICE_PACKAGES:
            os.makedirs(os.path.join(self.root, "installs", package.artifact.name, package.top))
        with mock.patch.object(provision, "resolve_artifact", side_effect=resolve):
            whole = androidsdk.ensure(self._session(interactive=False), androidsdk.DEVICE_PACKAGES)
            one = androidsdk.ensure(self._session(interactive=False), (androidsdk.PLATFORM_TOOLS,))
            # Found again without asking where installs go, or waiting for one under way.
            with mock.patch.object(provision.Session, "install_root", side_effect=AssertionError("asked")), mock.patch.object(provision.Session, "lock", side_effect=AssertionError("locked")):
                self.assertEqual(androidsdk.ensure(self._session(interactive=True), androidsdk.DEVICE_PACKAGES), whole)
        for package in androidsdk.DEVICE_PACKAGES:
            self.assertEqual(os.path.realpath(os.path.join(whole, package.path)), os.path.realpath(os.path.join(self.root, "installs", package.artifact.name, package.top)))
        self.assertEqual(os.listdir(one), [androidsdk.PLATFORM_TOOLS.path])

    def test_every_package_is_pinned(self) -> None:
        digests: set[str] = set()
        for package in androidsdk.DEVICE_PACKAGES:
            assert package.artifact.sha256 is not None
            digest = package.artifact.sha256("")
            self.assertRegex(digest, "^[0-9a-f]{64}$")
            digests.add(digest)
        self.assertEqual(len(digests), len(androidsdk.DEVICE_PACKAGES))


if __name__ == "__main__":
    unittest.main()
