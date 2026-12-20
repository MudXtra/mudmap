#!/usr/bin/env python3
"""One commit point for publication (DESIGN-r2 §16.2, §17.1).

  commit_publish.py publish --stage DIR --out OUT --name NAME
  commit_publish.py verify FINAL_DIR

publish: copies the staged result into OUT/.incoming-<random>/ (copy, fsync, sha256 verify of every file), writes the
folder manifest FILES.sha256, verifies the whole folder, makes it read-only, fsyncs every directory, then commits it with
one renameat2(RENAME_NOREPLACE) to OUT/NAME and fsyncs OUT.

  exit 0  published and durable
  exit 1  refused or failed before the rename: no final name; the .incoming-* folder is removed; OUT otherwise unchanged
  exit 5  the rename succeeded and fsync(OUT) failed: "published, durability uncertain: NAME". Nothing is deleted.

verify: re-verifies a final folder against the manifests inside it (FILES.sha256 for every file; for a generator also
gen/SHA256SUMS and gen.sha256; for an image also SHA256SUMS and IMAGE_ID). tools/build/verify-published.sh wraps it.

MUDMAPS_COMMIT_TEST_FAULT is a test-only fault hook. build-entry.sh runs this under env -i with a fixed environment that
never carries it.
"""
from __future__ import annotations

import ctypes
import errno
import hashlib
import os
import re
import secrets
import stat
import sys

RENAME_NOREPLACE = 1
AT_FDCWD = -100
NAME = re.compile(r"^(?:generator-[0-9a-f]{40}\.d|[0-9a-f]{12}-g[0-9]+\.[0-9]+\.[0-9]+)(?:\.r[1-9][0-9]*)?$")
REL = re.compile(r"^[A-Za-z0-9._@+-]+(?:/[A-Za-z0-9._@+-]+)*$")
MANIFEST = "FILES.sha256"


class Refused(Exception):
    pass


def fault(point: str) -> None:
    if os.environ.get("MUDMAPS_COMMIT_TEST_FAULT") == point:
        if point == "enospc":
            raise OSError(errno.ENOSPC, "No space left on device (injected)")
        raise OSError(errno.EIO, f"injected fault at {point}")


def sha256_fd(fd: int) -> str:
    h = hashlib.sha256()
    os.lseek(fd, 0, os.SEEK_SET)
    while True:
        b = os.read(fd, 1 << 20)
        if not b:
            return h.hexdigest()
        h.update(b)


def sha256_at(dirfd: int, rel: str) -> str:
    fd = open_nofollow(dirfd, rel, os.O_RDONLY)
    try:
        st = os.fstat(fd)
        if not stat.S_ISREG(st.st_mode):
            raise Refused(f"not a regular file: {rel}")
        return sha256_fd(fd)
    finally:
        os.close(fd)


def open_nofollow(dirfd: int, rel: str, flags: int, mode: int = 0o600) -> int:
    """Opens rel under dirfd one component at a time, never following a link."""
    parts = rel.split("/")
    cur = dirfd
    opened = []
    try:
        for p in parts[:-1]:
            cur = os.open(p, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC, dir_fd=cur)
            opened.append(cur)
        return os.open(parts[-1], flags | os.O_NOFOLLOW | os.O_CLOEXEC, mode, dir_fd=cur)
    finally:
        for fd in opened:
            os.close(fd)


def walk(dirfd: int, prefix: str = ""):
    """Yields ('d'|'f', rel) for everything under dirfd; any other type is refused."""
    for entry in sorted(os.listdir(dirfd)):
        rel = f"{prefix}{entry}"
        st = os.stat(entry, dir_fd=dirfd, follow_symlinks=False)
        if stat.S_ISDIR(st.st_mode):
            yield "d", rel
            sub = os.open(entry, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC, dir_fd=dirfd)
            try:
                yield from walk(sub, rel + "/")
            finally:
                os.close(sub)
        elif stat.S_ISREG(st.st_mode):
            yield "f", rel
        else:
            raise Refused(f"not a file or directory: {rel}")


def parse_sums(text: str, what: str) -> dict[str, str]:
    sums: dict[str, str] = {}
    for line in text.splitlines():
        m = re.fullmatch(r"([0-9a-f]{64})  (.+)", line)
        if not m or not REL.fullmatch(m[2]) or m[2] in sums:
            raise Refused(f"malformed {what} line: {line!r}")
        sums[m[2]] = m[1]
    if not sums:
        raise Refused(f"empty {what}")
    return sums


def read_small(dirfd: int, rel: str) -> str:
    fd = open_nofollow(dirfd, rel, os.O_RDONLY)
    try:
        data = b""
        while chunk := os.read(fd, 1 << 20):
            data += chunk
            if len(data) > 16 << 20:
                raise Refused(f"{rel} is too large")
        return data.decode("utf-8")
    finally:
        os.close(fd)


def verify_dirfd(dirfd: int, name: str) -> list[str]:
    """Verifies a (final or incoming) folder against the manifests inside it. Returns the file list."""
    entries = list(walk(dirfd))
    files = [rel for kind, rel in entries if kind == "f"]
    listed = parse_sums(read_small(dirfd, MANIFEST), MANIFEST)
    if set(listed) != set(files) - {MANIFEST}:
        missing = sorted(set(listed) - set(files))
        extra = sorted(set(files) - {MANIFEST} - set(listed))
        raise Refused(f"{MANIFEST} does not match the folder (missing {missing}, extra {extra})")
    for rel, digest in listed.items():
        if sha256_at(dirfd, rel) != digest:
            raise Refused(f"{rel} does not match {MANIFEST}")
    if name.startswith("generator-"):
        for required in ("gen.sha256", "PROVENANCE", "BUILD_ENV", "gen/SHA256SUMS"):
            if required not in files:
                raise Refused(f"generator folder lacks {required}")
        gen_files = {rel[4:] for rel in files if rel.startswith("gen/")} - {"SHA256SUMS"}
        sums = parse_sums(read_small(dirfd, "gen/SHA256SUMS"), "gen/SHA256SUMS")
        if set(sums) != gen_files:
            raise Refused("gen/SHA256SUMS does not list exactly the generator files")
        for rel, digest in sums.items():
            if listed[f"gen/{rel}"] != digest:
                raise Refused(f"gen/{rel} does not match gen/SHA256SUMS")
        if read_small(dirfd, "gen.sha256").strip() != listed["gen/SHA256SUMS"]:
            raise Refused("gen.sha256 does not match gen/SHA256SUMS")
        commit = name[len("generator-"):len("generator-") + 40]
        if f"commit {commit}" not in read_small(dirfd, "PROVENANCE").splitlines():
            raise Refused("PROVENANCE does not name the folder's commit")
    else:
        for required in ("SHA256SUMS", "IMAGE_ID", "COMMIT", "TABLES_IDENTITY", "BUILD_ENV"):
            if required not in files:
                raise Refused(f"image folder lacks {required}")
        if not re.fullmatch(r"sha256:[0-9a-f]{64}\n?", read_small(dirfd, "IMAGE_ID")):
            raise Refused("IMAGE_ID is not an image id")
        commit = read_small(dirfd, "COMMIT").strip()
        if not re.fullmatch(r"[0-9a-f]{40}", commit) or not name.startswith(commit[:12]):
            raise Refused("COMMIT does not match the folder name")
        sums = parse_sums(read_small(dirfd, "SHA256SUMS"), "SHA256SUMS")
        for rel, digest in sums.items():
            if rel not in listed or listed[rel] != digest:
                raise Refused(f"{rel} does not match SHA256SUMS")
    return files


def copy_tree(src_root: str, dstfd: int) -> dict[str, str]:
    """Copies the stage into dstfd (copy, fsync, verify each file). Returns rel -> sha256."""
    sums: dict[str, str] = {}
    srcfd = os.open(src_root, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
    try:
        for kind, rel in walk(srcfd):
            if not REL.fullmatch(rel) or rel == MANIFEST:
                raise Refused(f"staged name refused: {rel}")
            if kind == "d":
                parent, _, leaf = rel.rpartition("/")
                pfd = open_nofollow(dstfd, parent + "/.", os.O_RDONLY | os.O_DIRECTORY) if parent else os.dup(dstfd)
                try:
                    os.mkdir(leaf, 0o755, dir_fd=pfd)
                finally:
                    os.close(pfd)
                continue
            fault("copy")
            sfd = open_nofollow(srcfd, rel, os.O_RDONLY)
            try:
                st = os.fstat(sfd)
                mode = 0o555 if st.st_mode & 0o100 else 0o444
                dfd = open_nofollow(dstfd, rel, os.O_RDWR | os.O_CREAT | os.O_EXCL, 0o600)
                try:
                    h = hashlib.sha256()
                    while chunk := os.read(sfd, 1 << 20):
                        h.update(chunk)
                        view = memoryview(chunk)
                        while view:
                            fault("enospc")
                            n = os.write(dfd, view)
                            view = view[n:]
                    fault("fsync-file")
                    os.fsync(dfd)
                    os.fchmod(dfd, mode)
                    fault("verify")
                    if sha256_fd(dfd) != h.hexdigest() or sha256_fd(sfd) != h.hexdigest():
                        raise Refused(f"copy of {rel} does not verify")
                    sums[rel] = h.hexdigest()
                finally:
                    os.close(dfd)
            finally:
                os.close(sfd)
    finally:
        os.close(srcfd)
    return sums


def fsync_dirs(dirfd: int) -> None:
    """Makes every directory read-only and fsyncs it, deepest first; then the top."""
    for kind, rel in sorted(walk(dirfd), key=lambda e: -e[1].count("/")):
        if kind == "d":
            fd = open_nofollow(dirfd, rel + "/.", os.O_RDONLY | os.O_DIRECTORY)
            try:
                os.fchmod(fd, 0o555)
                fault("fsync-dir")
                os.fsync(fd)
            finally:
                os.close(fd)
    os.fchmod(dirfd, 0o555)
    fault("fsync-dir")
    os.fsync(dirfd)


def remove_tree(parentfd: int, name: str) -> None:
    try:
        fd = os.open(name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC, dir_fd=parentfd)
    except FileNotFoundError:
        return
    try:
        os.fchmod(fd, 0o700)
        for entry in os.listdir(fd):
            st = os.stat(entry, dir_fd=fd, follow_symlinks=False)
            if stat.S_ISDIR(st.st_mode):
                remove_tree(fd, entry)
            else:
                os.unlink(entry, dir_fd=fd)
    finally:
        os.close(fd)
    os.rmdir(name, dir_fd=parentfd)


def renameat2_noreplace(fd: int, old: str, new: str) -> None:
    if os.environ.get("MUDMAPS_COMMIT_TEST_FAULT") == "no-renameat2":
        raise Refused("renameat2 is unavailable (injected); a plain rename is never used")
    libc = ctypes.CDLL(None, use_errno=True)
    fn = getattr(libc, "renameat2", None)
    if fn is None:
        raise Refused("renameat2 is unavailable in libc; a plain rename is never used")
    fn.argtypes = [ctypes.c_int, ctypes.c_char_p, ctypes.c_int, ctypes.c_char_p, ctypes.c_uint]
    fn.restype = ctypes.c_int
    fault("rename")
    if fn(fd, os.fsencode(old), fd, os.fsencode(new), RENAME_NOREPLACE) != 0:
        e = ctypes.get_errno()
        if e == errno.EEXIST:
            raise Refused(f"{new} already exists; a published name is never replaced")
        if e in (errno.ENOSYS, errno.EINVAL):
            raise Refused(f"renameat2(RENAME_NOREPLACE) is not supported here ({os.strerror(e)}); a plain rename is never used")
        raise OSError(e, f"renameat2: {os.strerror(e)}")


def publish(stage: str, out: str, name: str) -> int:
    if not NAME.fullmatch(name):
        raise Refused(f"final name refused: {name!r}")
    outfd = os.open(out, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
    incoming = None
    try:
        try:
            os.stat(name, dir_fd=outfd, follow_symlinks=False)
            raise Refused(f"{out}/{name} already exists; a published name is never replaced")
        except FileNotFoundError:
            pass
        incoming = ".incoming-" + secrets.token_hex(8)
        os.mkdir(incoming, 0o700, dir_fd=outfd)
        infd = os.open(incoming, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC, dir_fd=outfd)
        try:
            sums = copy_tree(stage, infd)
            if not sums:
                raise Refused("empty stage")
            text = "".join(f"{sums[rel]}  {rel}\n" for rel in sorted(sums))
            mfd = os.open(MANIFEST, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600, dir_fd=infd)
            try:
                os.write(mfd, text.encode())
                fault("fsync-file")
                os.fsync(mfd)
                os.fchmod(mfd, 0o444)
            finally:
                os.close(mfd)
            fault("verify")
            verify_dirfd(infd, name)
            fsync_dirs(infd)
        finally:
            os.close(infd)
        fault("fsync-out-before")
        os.fsync(outfd)
        renameat2_noreplace(outfd, incoming, name)
        incoming = None  # committed: from here on nothing is ever deleted
        try:
            fault("fsync-out")
            os.fsync(outfd)
        except OSError as e:
            print(f"published, durability uncertain: {name} ({e})", file=sys.stderr)
            return 5
        print(f"published {out}/{name}")
        return 0
    finally:
        if incoming is not None:
            try:
                remove_tree(outfd, incoming)
            except OSError as e:
                print(f"commit_publish: could not remove {incoming}: {e}; delete it by hand", file=sys.stderr)
        os.close(outfd)


def main(argv: list[str]) -> int:
    try:
        if len(argv) == 7 and argv[0] == "publish" and argv[1] == "--stage" and argv[3] == "--out" and argv[5] == "--name":
            return publish(argv[2], argv[4], argv[6])
        if len(argv) == 2 and argv[0] == "verify":
            path = argv[1].rstrip("/")
            name = os.path.basename(path)
            if not NAME.fullmatch(name):
                raise Refused(f"not a final name: {name!r}")
            fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
            try:
                files = verify_dirfd(fd, name)
            finally:
                os.close(fd)
            print(f"verified {path}: {len(files)} files")
            return 0
        print("usage: commit_publish.py publish --stage DIR --out OUT --name NAME | verify FINAL_DIR", file=sys.stderr)
        return 1
    except (Refused, OSError, UnicodeDecodeError) as e:
        print(f"commit_publish: refused: {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
