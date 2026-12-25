#!/usr/bin/env python3
# Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.
"""Reduces a failure of ModelRecoveryTest to a few steps.

The test executes 40 to 99 random steps for each seed. This script repeats a failing seed, skips more and more of its steps
(CRYSTALDATA_RANDOM_SKIP), and keeps each step without which the failure does not occur any more.

    dotnet build xUnitTest/xUnitTest.csproj -c Release
    python xUnitTest/reduce.py 110715

The seed is a part of the error message, e.g. "Seed: 110715, Histories: 2/2, ...".
"""

import argparse
import locale
import os
import re
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path


def get_arguments():
    name = "xUnitTest.exe" if os.name == "nt" else "xUnitTest"
    program = Path(__file__).resolve().parent / "bin" / "Release" / "net11.0" / name
    parser = argparse.ArgumentParser(description="Reduces a failure of ModelRecoveryTest to a few steps.")
    parser.add_argument("seed", type=int, help="the seed in the error message")
    parser.add_argument("--message", default="", help="a part of the error message, if other failures must be ignored")
    parser.add_argument("--repeat", type=int, default=1, help="the maximum number of attempts, if the seed does not fail each time (default: 1)")
    parser.add_argument("--parallel", type=int, default=max(1, (os.cpu_count() or 4) // 4), help="the number of processes (default: a quarter of the processors)")
    parser.add_argument("--program", type=Path, default=program, help=f"the test program (default: {program})")
    return parser.parse_args()


def decode(data):
    try:
        return data.decode("utf-8")
    except UnicodeDecodeError:  # The console of Windows can use another encoding.
        return data.decode(locale.getpreferredencoding(False), "replace")


def run(arguments, skipped_steps):
    """Executes the seed, and returns the error message, or None if the test does not fail."""
    environment = dict(
        os.environ,
        CRYSTALDATA_RANDOM_SEEDS="1",
        CRYSTALDATA_RANDOM_OFFSET=str(arguments.seed),  # The first case of the test starts from seed 0.
        CRYSTALDATA_RANDOM_SKIP=",".join(map(str, sorted(skipped_steps))),
    )
    command = [str(arguments.program.resolve()), "--filter-class", "*ModelRecoveryTest"]
    pattern = re.compile(rf"InvalidOperationException : (Seed: {arguments.seed}, .*?)\r?\n\s*-+ (.*?)\r?\n")
    for _ in range(arguments.repeat):
        output = subprocess.run(command, env=environment, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, check=False).stdout
        for operations, message in pattern.findall(decode(output)):
            if arguments.message in message:
                return f"{operations}\n{message}"
    return None


def reduce(arguments, failure):
    steps = int(re.search(r"Steps: (\d+)", failure).group(1))
    skipped = set()
    size = steps // 2  # The number of steps that are removed at once
    with ThreadPoolExecutor(arguments.parallel) as executor:
        while size > 0:
            remaining = [x for x in range(steps) if x not in skipped]
            groups = [remaining[i:i + size] for i in range(0, len(remaining), size)]
            results = list(executor.map(lambda x: run(arguments, skipped.union(x)), groups))
            is_reduced = False
            for group, result in zip(groups, results):
                if result is not None and is_reduced:  # The other groups have been tested without the ones that were removed just now.
                    result = run(arguments, skipped.union(group))
                if result is not None:
                    skipped.update(group)
                    failure = result
                    is_reduced = True
            print(f"{steps - len(skipped)} of {steps} steps left (removed {size} at once)", flush=True)
            if not is_reduced or size > 1:
                size //= 2
    return skipped, failure


def main():
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(errors="replace")
    arguments = get_arguments()
    if not arguments.program.exists():
        sys.exit(f"Build the tests first: {arguments.program} does not exist.")
    failure = run(arguments, set())
    if failure is None:
        sys.exit(f"Seed {arguments.seed} does not fail. If it fails only sometimes, use --repeat.")
    skipped, failure = reduce(arguments, failure)
    print(f"\n{failure}\n\nTo repeat it, set these environment variables, and run ModelRecoveryTest:")
    print("CRYSTALDATA_RANDOM_SEEDS=1")
    print(f"CRYSTALDATA_RANDOM_OFFSET={arguments.seed}")
    print(f"CRYSTALDATA_RANDOM_SKIP={','.join(map(str, sorted(skipped)))}")


if __name__ == "__main__":
    main()
