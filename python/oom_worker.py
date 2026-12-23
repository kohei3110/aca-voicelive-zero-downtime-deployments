"""Allocate memory under an ACA container limit to verify the OOM failure signal."""

import sys
import time


target_mib = int(sys.argv[1])
chunk_mib = 16
chunks = []
allocated = 0
print(f"Allocating {target_mib} MiB in {chunk_mib} MiB increments", flush=True)
while allocated < target_mib:
    chunk = bytearray(chunk_mib * 1024 * 1024)
    for offset in range(0, len(chunk), 4096):
        chunk[offset] = 1
    chunks.append(chunk)
    allocated += chunk_mib
    print(f"Allocated and touched {allocated} MiB", flush=True)
    time.sleep(0.1)
