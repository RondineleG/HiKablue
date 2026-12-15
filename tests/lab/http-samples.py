"""Bounded synthetic samples inside a session lab client namespace."""
from http.client import HTTPConnection, HTTPException
from math import ceil
from statistics import median
from time import monotonic, sleep


def sample():
    # This fixture has no configurable destination, proxy or redirect handling.
    connection = HTTPConnection("10.80.1.100", 8080, timeout=1)
    try:
        connection.request("GET", "/")
        response = connection.getresponse()
        return response.status == 200 and response.read(64) == b"hikablue-m4-ok\n"
    except (OSError, HTTPException):
        return False
    finally:
        connection.close()


def main():
    samples = []
    failures = 0
    outage = None
    longest = 0.0
    for i in range(30):
        if i:
            sleep(1)
        start = monotonic()
        if sample():
            end = monotonic()
            samples.append((end - start) * 1000)
            if outage is not None:
                longest = max(longest, end - outage)
                outage = None
        else:
            failures += 1
            if outage is None:
                outage = start
    if outage is not None:
        longest = max(longest, monotonic() - outage)
    print(f"HTTP samples=30 failed={failures} longest_observed_outage_s={longest:.3f}")
    if samples:
        samples.sort()
        p95 = samples[ceil(0.95 * len(samples)) - 1]
        print(f"HTTP median_ms={median(samples):.2f} p95_ms={p95:.2f}")
    return int(failures > 0)


if __name__ == "__main__":
    raise SystemExit(main())
