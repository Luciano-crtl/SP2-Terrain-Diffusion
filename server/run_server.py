"""Entry point of the tile server: server\\.venv\\Scripts\\python.exe -I server\\run_server.py [--port N] ...

Run with -I (isolated): the script puts its own folder on sys.path, so nothing from the current directory is imported.
"""
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))

# Started by the game there is no console: send anything printed (tracebacks before logging is set up, library
# warnings) to a file next to the log.
if "--log" in sys.argv:
    try:
        log_path = Path(sys.argv[sys.argv.index("--log") + 1])
        log_path.parent.mkdir(parents=True, exist_ok=True)
        sys.stdout = sys.stderr = open(log_path.with_name(log_path.stem + ".stderr.txt"), "w", encoding="utf-8",
                                       buffering=1)
    except (IndexError, OSError):
        pass

# Cap the native thread pools before numpy / torch / onnxruntime load (sp2td/cpu.py).
from sp2td import cpu  # noqa: E402

try:
    cpu.set_thread_pools(int(sys.argv[sys.argv.index("--cpu-threads") + 1]) if "--cpu-threads" in sys.argv else 2)
except (IndexError, ValueError):
    cpu.set_thread_pools(2)

# The optional ONNX Runtime that can load AMD's MIGraphX must be found before the .venv's.
if "--migraphx" in sys.argv:
    from sp2td import migraphx  # noqa: E402

    migraphx.use_site()

from sp2td.server import main  # noqa: E402

if __name__ == "__main__":
    main()
