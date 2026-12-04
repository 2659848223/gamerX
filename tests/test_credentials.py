import pytest
from keyring.errors import PasswordDeleteError
from pydantic import SecretStr

from backend.credentials import CredentialStore, CredentialStoreError, SSHCredentials


class MemoryKeyring:
    def __init__(self) -> None:
        self.entries: dict[tuple[str, str], str] = {}

    def get_password(self, service: str, username: str) -> str | None:
        return self.entries.get((service, username))

    def set_password(self, service: str, username: str, password: str) -> None:
        self.entries[service, username] = password

    def delete_password(self, service: str, username: str) -> None:
        if self.entries.pop((service, username), None) is None:
            raise PasswordDeleteError("missing")


def test_credential_round_trip_and_idempotent_delete() -> None:
    store = CredentialStore(MemoryKeyring())
    expected = SSHCredentials(password=SecretStr("ssh-demo"), private_key=SecretStr("/tmp/demo"))
    store.save("gpu", expected)
    assert store.load("gpu") == expected
    assert "ssh-demo" not in repr(expected)
    assert "/tmp/demo" not in repr(expected)
    store.delete("gpu")
    store.delete("gpu")
    assert store.load("gpu") is None


def test_store_errors_do_not_echo_backend_values() -> None:
    class BrokenKeyring(MemoryKeyring):
        def set_password(self, service: str, username: str, password: str) -> None:
            raise RuntimeError(password)

    with pytest.raises(CredentialStoreError) as exc:
        CredentialStore(BrokenKeyring()).save("gpu", SSHCredentials(password=SecretStr("unique-secret")))

    assert "unique-secret" not in str(exc.value)
    assert exc.value.__suppress_context__
