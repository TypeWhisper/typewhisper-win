# Drives the plugin's own server and shows the whole traceback of a failed request.
import base64, io, json, os, sys, time, traceback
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
