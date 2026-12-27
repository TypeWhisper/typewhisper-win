"""The check for packages that lack the Visual C++ runtime; uses small synthetic PE files."""
import pathlib
import struct
import sys
import tempfile
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).parents[1]))
from native_runtime import imported_libraries, main, missing_runtime_files  # noqa: E402

SECTION_ADDRESS, SECTION_AT = 0x1000, 0x400


def pe(imports=(), delayed=(), machine=0x8664, managed=False):
    """A PE file with one section that holds the import tables."""
    body = bytearray(20 * (len(imports) + 1) + 32 * (len(delayed) + 1))
    delay_at = 20 * (len(imports) + 1)
    for index, name in enumerate(imports):
        struct.pack_into("<I", body, 20 * index + 12, SECTION_ADDRESS + len(body))
        body += name.encode() + b"\0"
    for index, name in enumerate(delayed):
        struct.pack_into("<I", body, delay_at + 32 * index + 4, SECTION_ADDRESS + len(body))
        body += name.encode() + b"\0"
    directories = [0] * 32
    directories[2 * 1] = SECTION_ADDRESS if imports else 0
    directories[2 * 13] = SECTION_ADDRESS + delay_at if delayed else 0
    directories[2 * 14] = SECTION_ADDRESS if managed else 0
    optional = struct.pack("<H", 0x20B).ljust(108, b"\0") + struct.pack("<I32I", 16, *directories)
    headers = b"MZ".ljust(0x3C, b"\0") + struct.pack("<I", 0x40)
    headers += b"PE\0\0" + struct.pack("<HHIIIHH", machine, 1, 0, 0, 0, len(optional), 0) + optional
    headers += b".rdata\0\0" + struct.pack("<IIII", len(body), SECTION_ADDRESS, len(body), SECTION_AT) + bytes(16)
    return headers.ljust(SECTION_AT, b"\0") + bytes(body)


class NativeRuntimeTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.package = pathlib.Path(directory.name)

    def add(self, path, data=b""):
        target = self.package / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)

    def test_reads_imports_and_delayed_imports(self):
        self.assertEqual(imported_libraries(pe(["KERNEL32.dll", "MSVCP140.dll"], ["VCOMP140.DLL"])),
                         ["KERNEL32.dll", "MSVCP140.dll", "VCOMP140.DLL"])

    def test_a_runtime_in_another_folder_does_not_count(self):
        # The whisper.cpp package had the files for the CPU folder only, and Windows looks beside the loaded file.
        for folder in ("runtimes/win-x64", "runtimes/vulkan/win-x64"):
            self.add(f"{folder}/whisper.dll", pe(["KERNEL32.dll", "MSVCP140.dll", "VCRUNTIME140.dll"]))
        self.add("runtimes/win-x64/msvcp140.dll")
        self.add("runtimes/win-x64/vcruntime140.dll")
        self.assertEqual(missing_runtime_files(self.package),
                         {"runtimes/vulkan/win-x64/whisper.dll": ["msvcp140.dll", "vcruntime140.dll"]})

    def test_programs_count_too(self):
        self.add("native/engine.exe", pe(["VCRUNTIME140.dll"]))
        self.assertEqual(missing_runtime_files(self.package), {"native/engine.exe": ["vcruntime140.dll"]})

    def test_ignores_what_needs_no_runtime_or_never_loads(self):
        self.add("plugin.dll", pe(["VCRUNTIME140.dll"], managed=True))
        self.add("runtimes/win-arm64/native/engine.dll", pe(["VCRUNTIME140.dll"], machine=0xAA64))
        # Part of Windows, and the .NET runtime's own copy.
        self.add("runtimes/win-x64/native/engine.dll", pe(["msvcp_win.dll", "api-ms-win-crt-runtime-l1-1-0.dll", "ucrtbase.dll"]))
        self.add("runtimes/win-x64/native/notes.dll", b"not a PE file")
        self.assertEqual(missing_runtime_files(self.package), {})

    def test_a_missing_folder_fails(self):
        self.assertEqual(main([str(self.package / "portable-hots")]), 1)

    def test_a_folder_without_native_files_fails_only_where_some_are_expected(self):
        self.add("plugin.dll", pe(["VCRUNTIME140.dll"], managed=True))
        self.assertEqual(main([str(self.package)]), 0)
        self.assertEqual(main([str(self.package), "--native"]), 1)
        self.add("runtimes/win-x64/engine.dll", pe(["VCRUNTIME140.dll"]))
        self.assertEqual(main([str(self.package), "--native"]), 1)
        self.add("runtimes/win-x64/vcruntime140.dll", pe(["KERNEL32.dll"]))
        self.assertEqual(main([str(self.package), "--native"]), 0)


if __name__ == "__main__":
    unittest.main()
