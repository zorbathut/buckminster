"""The key an Android export is signed with, which is the developer's: a keystore file of theirs, one key in it by its alias, and the password, which is asked for or comes from PASSWORD_ENV. Nothing here makes a key or remembers one, and the password reaches Java's and Google's tools through their environment alone, never a command line, which every account on the machine can read."""

import getpass
import hashlib
import os
import subprocess
import tempfile
import zipfile
from dataclasses import dataclass, field

from lib import androidprocessor
from lib import util

# Where a build server puts the keystore's password.
PASSWORD_ENV = "BUCKMINSTER_ANDROID_KEYSTORE_PASSWORD"
# The variable the signing tools are told to read it from.
_TOOL_PASSWORD_ENV = "BUCKMINSTER_SIGNING_PASSWORD"
# The owner of the debug keys that Android's own tools and .NET's make for development, all with the same published password.
_DEBUG_OWNER = b"Android Debug"


class SigningError(Exception):
    """The key can't be used, or signing failed; the message is complete."""


@dataclass(frozen=True)
class Request:
    """The key asked for."""

    keystore: str
    alias: str


@dataclass(frozen=True)
class Key:
    keystore: str
    alias: str
    password: str = field(repr=False)
    # The SHA-256 of its certificate, in lowercase and without colons.
    certificate: str


def password(given: str | None, terminal: bool) -> str:
    """The keystore's password: `given`, PASSWORD_ENV's value, or else what the user types, when there is a `terminal` to ask at."""
    password = given
    if password is None and terminal:
        password = getpass.getpass("The keystore's password: ")
    if not password:
        raise SigningError(f"the keystore's password is needed: type it when asked, or set {PASSWORD_ENV}")
    return password


def _java(tool: list[str], password: str) -> subprocess.CompletedProcess[bytes]:
    return subprocess.run(tool, env={**os.environ, _TOOL_PASSWORD_ENV: password}, stdin=subprocess.DEVNULL, capture_output=True)


def _said(completed: subprocess.CompletedProcess[bytes]) -> str:
    lines = (completed.stdout + b"\n" + completed.stderr).decode("utf-8", errors="replace").splitlines()
    # Without where in its own code a tool gave up.
    return " ".join(line.strip() for line in lines if line.strip() and not line.startswith("\tat "))


def open_key(jdk: str, build_tools: str, request: Request, password: str) -> Key:
    """The key, once it has signed something each way, so that a wrong password or alias, or a kind of key that Android doesn't take, is refused before anything is built."""
    if not os.path.isfile(request.keystore):
        raise SigningError(f"{request.keystore}, the keystore, isn't a file; keep a key of your own there (Java's keytool makes one), and never lose it or its password")
    # In English whatever the machine's language, since the message goes into one.
    exported = _java([os.path.join(jdk, "bin", "keytool"), "-J-Duser.language=en", "-exportcert", "-keystore", request.keystore, "-alias", request.alias, "-storepass:env", _TOOL_PASSWORD_ENV], password)
    if exported.returncode != 0:
        raise SigningError(f"can't read the key '{request.alias}' from {request.keystore}: {_said(exported)}")
    if _DEBUG_OWNER in exported.stdout:
        raise SigningError(f"'{request.alias}' in {request.keystore} is a debug key, which anyone could sign an update to your game with, and which Google Play refuses; use a key of your own")
    key = Key(request.keystore, request.alias, password, hashlib.sha256(exported.stdout).hexdigest())
    with tempfile.TemporaryDirectory() as scratch:
        trial = os.path.join(scratch, "trial.zip")
        with zipfile.ZipFile(trial, "w") as archive:
            archive.writestr("trial", "")
        try:
            sign_bundle(jdk, key, trial, os.path.join(scratch, "signed.zip"))
            sign_apk(jdk, build_tools, key, trial, os.path.join(scratch, "signed.apk"))
        except SigningError as error:
            raise SigningError(f"{error} (it takes an RSA or EC key, whose password is its keystore's)") from error
    return key


def sign_bundle(jdk: str, key: Key, unsigned: str, signed: str) -> None:
    completed = _java([os.path.join(jdk, "bin", "jarsigner"), "-J-Duser.language=en", "-keystore", key.keystore, "-storepass:env", _TOOL_PASSWORD_ENV, "-signedjar", signed, unsigned, key.alias], key.password)
    if completed.returncode != 0:
        raise SigningError(f"can't sign with the key '{key.alias}': {_said(completed)}")


def sign_apk(jdk: str, build_tools: str, key: Key, unsigned: str, signed: str) -> None:
    """`unsigned` must be aligned already, which signing keeps."""
    password = f"env:{_TOOL_PASSWORD_ENV}"
    # Its scheme 4 would only add a file for installs over adb.
    completed = _java([os.path.join(jdk, "bin", "java"), "-jar", os.path.join(build_tools, "lib", "apksigner.jar"), "sign", "--ks", key.keystore, "--ks-key-alias", key.alias, "--ks-pass", password, "--key-pass", password, "--v4-signing-enabled", "false", "--min-sdk-version", str(androidprocessor.MINIMUM_API), "--in", unsigned, "--out", signed], key.password)
    if completed.returncode != 0:
        raise SigningError(f"can't sign with the key '{key.alias}': {_said(completed)}")


def kept_by_git(path: str) -> bool:
    """Whether git has the file or would take it up: it is in a repository, and not ignored there. Raises util.GitError when git can't say."""
    directory, name = os.path.split(os.path.realpath(path))
    above = directory
    while not os.path.lexists(os.path.join(above, ".git")):
        if os.path.dirname(above) == above:
            return False
        above = os.path.dirname(above)
    return bool(util.git_ls_files(directory, ["--cached", "--others", "--exclude-standard", "--", name]))
