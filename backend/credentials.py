"""SSH credentials live in the platform's protected credential store."""

import json
import re
import sys
from typing import Protocol

from keyring.errors import PasswordDeleteError
from pydantic import BaseModel, ConfigDict, SecretStr, ValidationError


class SSHCredentials(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")

    password: SecretStr | None = None
    private_key: SecretStr | None = None
    passphrase: SecretStr | None = None


class CredentialBackend(Protocol):
    def get_password(self, service: str, username: str) -> str | None: ...

    def set_password(self, service: str, username: str, password: str) -> None: ...

    def delete_password(self, service: str, username: str) -> None: ...


class CredentialStoreError(RuntimeError):
    """The operating system could not safely access a credential."""


def _system_backend() -> CredentialBackend:
    if sys.platform == "win32":
        from keyring.backends.Windows import WinVaultKeyring

        return WinVaultKeyring()  # type: ignore[no-untyped-call]
    if sys.platform == "darwin":
        from keyring.backends.macOS import Keyring as MacKeyring

        return MacKeyring()
    if sys.platform.startswith("linux"):
        from keyring.backends.SecretService import Keyring as SecretServiceKeyring

        return SecretServiceKeyring()
    raise CredentialStoreError("No supported system credential store on this platform")


class CredentialStore:
    _service = "lumine-pilot.ssh"
    _reference = re.compile(r"[A-Za-z0-9_.-]{1,80}\Z")

    def __init__(self, backend: CredentialBackend | None = None) -> None:
        self._backend = backend

    @property
    def backend(self) -> CredentialBackend:
        if self._backend is None:
            self._backend = _system_backend()
        return self._backend

    def save(self, reference: str, credentials: SSHCredentials) -> None:
        self._validate(reference)
        payload = {
            key: secret.get_secret_value()
            for key in ("password", "private_key", "passphrase")
            if isinstance(secret := getattr(credentials, key), SecretStr)
        }
        try:
            self.backend.set_password(self._service, reference, json.dumps(payload))
        except Exception:
            raise CredentialStoreError("Could not save credentials to the system store") from None

    def load(self, reference: str) -> SSHCredentials | None:
        self._validate(reference)
        try:
            payload = self.backend.get_password(self._service, reference)
        except Exception:
            raise CredentialStoreError("Could not read credentials from the system store") from None
        try:
            return None if payload is None else SSHCredentials.model_validate_json(payload)
        except ValidationError:
            raise CredentialStoreError("The stored SSH credential has an invalid format") from None

    def delete(self, reference: str) -> None:
        self._validate(reference)
        try:
            self.backend.delete_password(self._service, reference)
        except PasswordDeleteError:
            if self.load(reference) is not None:
                raise CredentialStoreError("Could not delete the stored SSH credential") from None
        except Exception:
            raise CredentialStoreError("Could not delete the stored SSH credential") from None

    def _validate(self, reference: str) -> None:
        if self._reference.fullmatch(reference) is None:
            raise ValueError("Invalid SSH credential reference")
