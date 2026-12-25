# Drives the plugin's own server and shows the whole traceback of a failed request.
import base64, ctypes, faulthandler, io, json, os, sys, threading, time, traceback
from ctypes import wintypes
faulthandler.enable(file=sys.stdout)
class Counters(ctypes.Structure):
    _fields_ = [("cb", wintypes.DWORD), ("faults", wintypes.DWORD)] + [(n, ctypes.c_size_t) for n in ("peak_ws", "ws", "a", "b", "c", "d", "commit", "peak_commit")]
class Memory(ctypes.Structure):
    _fields_ = [("cb", wintypes.DWORD), ("load", wintypes.DWORD)] + [(n, ctypes.c_uint64) for n in ("total", "free", "limit", "commit_free", "e", "f", "g")]
ctypes.windll.kernel32.GetCurrentProcess.restype = wintypes.HANDLE
def watch():
    while True:
        c = Counters(cb=ctypes.sizeof(Counters)); ctypes.windll.psapi.GetProcessMemoryInfo(wintypes.HANDLE(ctypes.windll.kernel32.GetCurrentProcess()), ctypes.byref(c), c.cb)
        m = Memory(cb=ctypes.sizeof(Memory)); ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(m))
        print(f"==    memory: this process {c.commit / 2**30:.1f} GB (peak {c.peak_commit / 2**30:.1f}), PC {m.total / 2**30:.0f} GB, free {m.free / 2**30:.1f}, still to commit {m.commit_free / 2**30:.1f}", flush=True)
        time.sleep(4)
threading.Thread(target=watch, daemon=True).start()
scripts, data, wav = sys.argv[1:4]
sys.path.insert(0, scripts)
os.environ.update(HF_HOME=os.path.join(data, "hf"), TYPEWHISPER_MODEL_DIR=os.path.join(data, "model"), TYPEWHISPER_DEVICE="Cpu")
import granite_speech_server as server
start = time.time()
def respond(answer):
    if sys.exc_info()[0]:
        for line in traceback.format_exc().splitlines(): print("==   ", line, flush=True)
    print(f"== answer after {time.time() - start:.0f} s: {json.dumps(answer)[:600]}", flush=True)
server.respond = respond
audio = base64.b64encode(open(wav, "rb").read()).decode()
sys.stdin = io.StringIO("\n".join(json.dumps(c) for c in [
    {"cmd": "load", "req_id": 1}, {"cmd": "transcribe", "audio_base64": audio, "translate": False, "language": None, "req_id": 2},
    {"cmd": "transcribe", "audio_base64": audio, "translate": False, "language": "en", "req_id": 3}, {"cmd": "quit", "req_id": 4}]))
try: server.cmd_serve()
except BaseException: traceback.print_exc(file=sys.stdout)
