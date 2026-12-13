"""Run two Release builds of --matrix or --lifecycle in alternating order; save the raw results."""
import argparse
import csv
import io
import os
import statistics
import subprocess
from pathlib import Path


def pin(mask):
    if os.name == 'nt':
        import ctypes as c
        api = c.WinDLL('kernel32', use_last_error=True)
        if not api.SetProcessAffinityMask(c.c_void_p(-1), c.c_size_t(mask)):
            raise c.WinError(c.get_last_error())
    else:
        os.sched_setaffinity(0, {i for i in range(mask.bit_length()) if mask & (1 << i)})


def run(folder, mode, *names):
    out = subprocess.check_output(['dotnet', folder / 'CommandStream.Profile.dll', mode, *names], text=True)
    return list(csv.DictReader(io.StringIO(out)))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('a', type=Path)
    parser.add_argument('b', type=Path)
    parser.add_argument('csv', type=Path)
    parser.add_argument('--pairs', type=int, default=6)
    parser.add_argument('--mask', type=lambda s: int(s, 0))
    parser.add_argument('--lifecycle', action='store_true')
    args = parser.parse_args()
    mode = '--lifecycle' if args.lifecycle else '--matrix'
    if args.mask:
        pin(args.mask)
    if args.pairs < 1:
        parser.error('pairs must be positive')
    harness = 'CommandStream.Profile.dll'
    if (args.a / harness).read_bytes() != (args.b / harness).read_bytes():
        parser.error('copy the same Release harness to both directories and swap only MiniArch.dll')
    names = [row['case'] for row in run(args.a, mode)]
    ratios = []
    phases = ('record', 'submit', 'replay', 'B/frame') if args.lifecycle else ('record', 'submit', 'B/frame')
    print('case                    A us    B us   gain    range of paired gains  ', *(k + ' A/B' for k in phases))
    with args.csv.open('x', newline='') as f:
        writer = None
        for name in names:
            rows = [[], []]
            oracle = None
            for i in range(args.pairs):
                for side in (i % 2, 1 - i % 2):
                    row, = run((args.a, args.b)[side], mode, name)
                    if not writer:
                        writer = csv.DictWriter(f, fieldnames=['side', 'pair', *row])
                        writer.writeheader()
                    writer.writerow(dict(side='AB'[side], pair=i, **row))
                    result = [row[k] for k in ('case', 'frames', 'live', 'checksum', 'canonical', 'wire')]
                    if oracle is not None and result != oracle:
                        raise ValueError(f'{name}: result mismatch {result} vs {oracle}')
                    oracle = result
                    rows[side].append(row)
            f.flush()
            def med(key):
                return [statistics.median(float(r[key]) for r in group) for group in rows]
            a, b = med('us')
            ratios.append(a / b)
            spread = [float(x['us']) / float(y['us']) - 1 for x, y in zip(*rows)]
            print(f'{name:20} {a:7.3f} {b:7.3f} {a/b-1:+7.1%} [{min(spread):+7.1%},{max(spread):+7.1%}]  ',
                  *('/'.join(f'{v:.3f}' for v in med(key)) for key in phases), flush=True)
    if args.lifecycle:  # cancellation stress and ordinary workloads are not a composite score
        return
    print(f'geomean throughput gain: {statistics.geometric_mean(ratios)-1:+.2%}')


if __name__ == '__main__':
    main()
