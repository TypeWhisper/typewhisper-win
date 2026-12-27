"""Finds native x64 files in a plugin package that need the Visual C++ runtime without having it beside them.

Windows does not include that runtime. Build machines have it installed, so a package without the files works there and
fails on PCs without the redistributable. Copy-MsvcRuntime.ps1 adds them to a package.
"""

import argparse
import pathlib
import re
import struct
import sys

RUNTIME = re.compile(r"(msvcp|vcruntime|vcomp|concrt)\d[\w]*\.dll", re.IGNORECASE)
X64 = 0x8664
# Data directories of a PE file.
IMPORTS, DELAY_IMPORTS, CLR_HEADER = 1, 13, 14


def imported_libraries(data):
    """Names of the DLLs a native x64 PE file imports; None for anything else, such as managed assemblies."""
    if data[:2] != b"MZ" or len(data) < 0x40:
        return None
    header = struct.unpack_from("<I", data, 0x3C)[0]
    if data[header:header + 4] != b"PE\0\0":
        return None
    machine, section_count = struct.unpack_from("<HH", data, header + 4)
    if machine != X64:
        return None
    optional = header + 24
    sections_at = optional + struct.unpack_from("<H", data, header + 20)[0]
    directory_count = struct.unpack_from("<I", data, optional + 108)[0]
    directories = [struct.unpack_from("<I", data, optional + 112 + 8 * index)[0] for index in range(directory_count)]
    directories += [0] * (16 - directory_count)
    if directories[CLR_HEADER]:
        return None
    sections = [struct.unpack_from("<IIII", data, sections_at + 40 * index + 8) for index in range(section_count)]

    def offset(address):
        for virtual_size, virtual_address, raw_size, raw_address in sections:
            if virtual_address <= address < virtual_address + max(virtual_size, raw_size):
                return address - virtual_address + raw_address
        raise ValueError(f"address {address:#x} is outside the file")

    def names(directory, entry_size, name_field):
        if not directories[directory]:
            return
        entry = offset(directories[directory])
        while name := struct.unpack_from("<I", data, entry + name_field)[0]:
            start = offset(name)
            yield data[start:data.index(b"\0", start)].decode("ascii")
            entry += entry_size

    return [*names(IMPORTS, 20, 12), *names(DELAY_IMPORTS, 32, 4)]


def native_files(package):
    """Yields each native x64 file below package with the names of the DLLs it imports."""
    for path in sorted(pathlib.Path(package).rglob("*")):
        if path.suffix.lower() in (".dll", ".exe", ".node") and path.is_file():
            imports = imported_libraries(path.read_bytes())
            if imports is not None:
                yield path, imports


def missing_runtime_files(package):
    """Maps each native file below package to the Visual C++ runtime files it imports that are not in its folder."""
    result = {}
    for path, imports in native_files(package):
        beside = {item.name.lower() for item in path.parent.iterdir()}
        missing = sorted({name.lower() for name in imports if RUNTIME.fullmatch(name)} - beside)
        if missing:
            result[path.relative_to(package).as_posix()] = missing
    return result


def main(arguments):
    """Checks one folder. With --native it must hold native files, so a wrong folder does not pass as a clean one."""
    parser = argparse.ArgumentParser(description=main.__doc__)
    parser.add_argument("package", type=pathlib.Path)
    parser.add_argument("--native", action="store_true")
    options = parser.parse_args(arguments)
    if not options.package.is_dir():
        print(f"{options.package} does not exist")
        return 1
    count = sum(1 for _ in native_files(options.package))
    if options.native and not count:
        print(f"{options.package} has no native x64 files, but this plugin ships some")
        return 1
    failures = missing_runtime_files(options.package)
    for path, missing in failures.items():
        print(f"{path} needs {', '.join(missing)} beside it (see eng/Copy-MsvcRuntime.ps1)")
    if not failures:
        print(f"{count} native files checked")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
