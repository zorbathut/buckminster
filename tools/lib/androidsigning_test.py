"""Unit tests for the key an Android export is signed with: where its password comes from, and whether git would keep the key. What the signing tools say of real keys test-all's export-android row covers, since it has them."""

import os
import subprocess
import tempfile
import unittest
from unittest import mock

from lib import androidsigning
from lib import util


class Password(unittest.TestCase):
    def test_a_user_is_asked_only_without_the_variable_and_a_script_is_told_of_it(self) -> None:
        with mock.patch("getpass.getpass", return_value="typed"):
            self.assertEqual(androidsigning.password("given", terminal=True), "given")
            self.assertEqual(androidsigning.password(None, terminal=True), "typed")
        for given in (None, ""):
            with self.subTest(given=given), self.assertRaises(androidsigning.SigningError) as raised:
                androidsigning.password(given, terminal=False)
            self.assertIn(androidsigning.PASSWORD_ENV, str(raised.exception))


class OpenKey(unittest.TestCase):
    def test_a_keystore_that_isnt_there_is_refused_by_name(self) -> None:
        with self.assertRaises(androidsigning.SigningError) as raised:
            androidsigning.open_key("/no/jdk", "/no/build-tools", androidsigning.Request("/no/keys.jks", "upload"), "secret")
        self.assertIn("/no/keys.jks", str(raised.exception))
        self.assertNotIn("secret", str(raised.exception))

    def test_a_key_never_shows_its_password(self) -> None:
        self.assertNotIn("secret", repr(androidsigning.Key("k.jks", "upload", "secret", "ab")))


class KeptByGit(unittest.TestCase):
    def test_a_key_is_kept_unless_it_is_outside_or_ignored(self) -> None:
        with tempfile.TemporaryDirectory() as root:
            repository = os.path.join(root, "game")
            subprocess.run(["git", "init", "--quiet", repository], check=True)
            with open(os.path.join(repository, ".gitignore"), "w", encoding="utf-8") as handle:
                handle.write("ignored.jks\n")
            for path, kept in ((os.path.join(root, "outside.jks"), False), (os.path.join(repository, "ignored.jks"), False), (os.path.join(repository, "key.jks"), True)):
                with self.subTest(path=path):
                    open(path, "wb").close()
                    self.assertEqual(androidsigning.kept_by_git(path), kept)
            # Git that can't say is no answer.
            with open(os.path.join(repository, ".git", "HEAD"), "w", encoding="utf-8") as handle:
                handle.write("broken")
            with self.assertRaises(util.GitError):
                androidsigning.kept_by_git(os.path.join(repository, "key.jks"))


if __name__ == "__main__":
    unittest.main()
