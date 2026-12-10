"""Controlled, read-only FTP/SFTP fixtures. Never bind outside loopback."""

import argparse
import io
import ipaddress
import json
import logging
import os
from pathlib import Path
import socket
import stat
import tempfile
import threading
import time

import paramiko
from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import FTPHandler
from pyftpdlib.servers import FTPServer


ACCOUNTS = {"empty": "", "spaces": "   ", "padded": " password ", "normal": "password"}
FILES = {"/display/sample.vtx": b"loopback ftp qa\n", "/display/assets/example.txt": b"asset qa\n"}
DIRECTORIES = {"/", "/display", "/display/assets"}


def attributes(path):
    result = paramiko.SFTPAttributes()
    result.filename = path.rsplit("/", 1)[-1]
    result.st_mode = (stat.S_IFDIR | 0o555) if path in DIRECTORIES else (stat.S_IFREG | 0o444)
    result.st_size = len(FILES.get(path, b""))
    result.st_uid = result.st_gid = 0
    result.st_atime = result.st_mtime = 0
    return result


class ReadOnlySftp(paramiko.SFTPServerInterface):
    def list_folder(self, path):
        path = path.rstrip("/") or "/"
        if path not in DIRECTORIES:
            return paramiko.SFTP_NO_SUCH_FILE
        prefix = path.rstrip("/") + "/"
        return [attributes(name) for name in sorted(DIRECTORIES | FILES.keys())
                if name.startswith(prefix) and name != path and "/" not in name[len(prefix):]]

    def stat(self, path):
        return attributes(path) if path in DIRECTORIES or path in FILES else paramiko.SFTP_NO_SUCH_FILE

    lstat = stat

    def open(self, path, flags, attr):
        if flags & (os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND):
            return paramiko.SFTP_PERMISSION_DENIED
        if path not in FILES:
            return paramiko.SFTP_NO_SUCH_FILE
        handle = paramiko.SFTPHandle(flags)
        handle.readfile = io.BytesIO(FILES[path])
        return handle


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--host", default="127.0.0.123")
    parser.add_argument("--ftp-port", type=int, default=0)
    parser.add_argument("--sftp-port", type=int, default=0)
    parser.add_argument("--ready", type=Path, required=True)
    parser.add_argument("--audit", type=Path, required=True)
    args = parser.parse_args()
    if not ipaddress.ip_address(args.host).is_loopback:
        parser.error("Only a loopback address is permitted")
    logging.basicConfig(level=logging.ERROR)
    audit_lock = threading.Lock()

    def audit(protocol, username, password, accepted):
        with audit_lock, args.audit.open("a", encoding="utf-8") as output:
            output.write(json.dumps({"protocol": protocol, "username": username,
                                     "password_length": len(password), "accepted": accepted}) + "\n")

    class SshAuthentication(paramiko.ServerInterface):
        def check_auth_password(self, username, password):
            accepted = username in ACCOUNTS and ACCOUNTS[username] == password
            audit("SFTP", username, password, accepted)
            return paramiko.AUTH_SUCCESSFUL if accepted else paramiko.AUTH_FAILED

        def get_allowed_auths(self, username):
            return "password"

        def check_channel_request(self, kind, chanid):
            return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    class AuditedAuthorizer(DummyAuthorizer):
        def validate_authentication(self, username, password, handler):
            accepted = username == "anonymous" or (username in ACCOUNTS and ACCOUNTS[username] == password)
            audit("FTP", username, password, accepted)
            return super().validate_authentication(username, password, handler)

    host_key = paramiko.RSAKey.generate(2048)
    transports = []

    def serve_ssh_connection(connection):
        transport = paramiko.Transport(connection)
        transports.append(transport)
        transport.add_server_key(host_key)
        transport.set_subsystem_handler("sftp", paramiko.SFTPServer, ReadOnlySftp)
        try:
            transport.start_server(server=SshAuthentication())
            while transport.is_active():
                time.sleep(0.05)
        except (EOFError, OSError, paramiko.SSHException):
            pass
        finally:
            transport.close()
            transports.remove(transport)

    with tempfile.TemporaryDirectory(prefix="panel-extractor-qa-") as root:
        for path, contents in FILES.items():
            target = Path(root) / path.lstrip("/")
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(contents)
        authorizer = AuditedAuthorizer()
        for username, password in ACCOUNTS.items():
            authorizer.add_user(username, password, root, perm="elr")
        authorizer.add_anonymous(root, perm="elr")

        class ReadOnlyFtp(FTPHandler):
            pass

        ReadOnlyFtp.authorizer = authorizer
        ReadOnlyFtp.auth_failed_timeout = 0
        ftp = FTPServer((args.host, args.ftp_port), ReadOnlyFtp)
        ssh = socket.socket()
        try:
            ssh.bind((args.host, args.sftp_port))
            ssh.listen(16)
            ssh.settimeout(0.1)
            threading.Thread(target=ftp.serve_forever, kwargs={"timeout": 0.1}, daemon=True).start()
            args.ready.write_text(json.dumps({"host": args.host,
                                              "ftp_port": ftp.socket.getsockname()[1],
                                              "sftp_port": ssh.getsockname()[1]}), encoding="utf-8")
            while not args.ready.with_suffix(".stop").exists():
                try:
                    connection, _ = ssh.accept()
                except socket.timeout:
                    continue
                threading.Thread(target=serve_ssh_connection, args=(connection,), daemon=True).start()
        finally:
            ssh.close()
            ftp.close_all()
            for transport in transports[:]:
                transport.close()


if __name__ == "__main__":
    main()
