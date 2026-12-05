"""Start the Lumine Pilot console API and frontend."""

import argparse
import os

import uvicorn

from .app import create_app


def main() -> None:
    parser = argparse.ArgumentParser(description="Lumine Pilot control console")
    parser.add_argument("--host", default=os.environ.get("LUMINE_HOST", "127.0.0.1"))
    parser.add_argument("--port", type=int, default=int(os.environ.get("LUMINE_PORT", "8765")))
    args = parser.parse_args()
    if args.host not in {"127.0.0.1", "::1", "localhost"} and not os.environ.get("LUMINE_API_TOKEN"):
        parser.error("LUMINE_API_TOKEN is required for a non-loopback listener")
    uvicorn.run(create_app(), host=args.host, port=args.port)


if __name__ == "__main__":
    main()
