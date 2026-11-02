"""Summarize Measure-Memory.ps1 output, without application content or dependencies."""
import argparse
import csv
import json
import math
from pathlib import Path
from statistics import median


def summarize(rows, logical_processors):
    metrics = {}
    for name in ("WorkingSetBytes", "PrivateWorkingSetBytes", "PrivateBytes"):
        values = sorted(int(row[name]) / 1048576 for row in rows if row[name])
        metric_name = "PrivateCommitMiB" if name == "PrivateBytes" else name.replace("Bytes", "MiB")
        metrics[metric_name] = {
            "min": round(min(values), 3),
            "median": round(median(values), 3),
            "p95": round(values[math.ceil(len(values) * 0.95) - 1], 3),
            "max": round(max(values), 3),
            "last": round(int(rows[-1][name]) / 1048576, 3) if rows[-1][name] else None,
        } if values else None
    elapsed = float(rows[-1]["ElapsedSeconds"]) - float(rows[0]["ElapsedSeconds"])
    cpu_seconds = (float(rows[-1]["CpuMilliseconds"]) - float(rows[0]["CpuMilliseconds"])) / 1000
    return {
        "samples": len(rows),
        "observedSpanSeconds": round(elapsed, 3),
        "startUtc": rows[0]["TimestampUtc"],
        "endUtc": rows[-1]["TimestampUtc"],
        "metrics": metrics,
        "cpuSecondsBetweenEndpoints": round(cpu_seconds, 6),
        "cpuPercentOfMachine": round(cpu_seconds / elapsed / logical_processors * 100, 5) if elapsed else None,
        "handlesFirstLast": [int(rows[0]["Handles"]), int(rows[-1]["Handles"])],
        "threadsFirstLast": [int(rows[0]["Threads"]), int(rows[-1]["Threads"])],
        "lifetimePeakWorkingSetMiB": round(max(int(row["PeakWorkingSetBytes"]) for row in rows) / 1048576, 3),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--plot", action="store_true", help="Also render a PNG chart (requires matplotlib)")
    args = parser.parse_args()
    metadata = json.loads((args.directory / "metadata.json").read_text(encoding="utf-8-sig"))
    with (args.directory / "samples.csv").open(encoding="utf-8-sig", newline="") as stream:
        rows = list(csv.DictReader(stream))
    if not rows:
        raise SystemExit("No samples")
    phases = {}
    for phase in dict.fromkeys(row["Phase"] for row in rows):
        selected = [row for row in rows if row["Phase"] == phase]
        end = float(selected[-1]["ElapsedSeconds"])
        tail = [row for row in selected if float(row["ElapsedSeconds"]) >= end - 60]
        phases[phase] = {
            "wholePhase": summarize(selected, metadata["LogicalProcessors"]),
            "last60Seconds": summarize(tail, metadata["LogicalProcessors"]),
        }
    result = {
        "units": "MiB (1024*1024 bytes); p95 uses nearest rank; CPU percent normalized across logical processors",
        "sampledPeakCaveat": "Sampled maxima can miss transient peaks; lifetimePeakWorkingSet is an OS high-water mark including shared resident pages.",
        "phases": phases,
    }
    path = args.directory / "summary.json"
    path.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    if args.plot:
        import matplotlib
        matplotlib.use("Agg")
        import matplotlib.pyplot as plt

        fig, ax = plt.subplots(figsize=(11, 4.8), layout="constrained")
        minutes = [float(row["ElapsedSeconds"]) / 60 for row in rows]
        for column, label, color in (
            ("WorkingSetBytes", "Total working set (includes shared pages)", "#64748b"),
            ("PrivateBytes", "Private committed memory", "#2563eb"),
            ("PrivateWorkingSetBytes", "Private working set", "#059669"),
        ):
            ax.plot(minutes, [int(row[column]) / 1048576 if row[column] else math.nan for row in rows], label=label, color=color, linewidth=1.7)
        for phase, color, label in (
            ("idle-initial-hidden", "#059669", "Initial hidden idle"),
            ("ui-exercise", "#d97706", "UI exercise"),
            ("idle-after-ui-hidden", "#2563eb", "Post-UI hidden idle"),
        ):
            selected = [float(row["ElapsedSeconds"]) / 60 for row in rows if row["Phase"] == phase]
            if selected:
                ax.axvspan(min(selected), max(selected), color=color, alpha=0.07)
                ax.text((min(selected) + max(selected)) / 2, 0.98, label, transform=ax.get_xaxis_transform(), ha="center", va="top", fontsize=8)
        ax.set(xlabel="Minutes since sampling began", ylabel="MiB", title="Clip / Release x64 / 2026-11-02 / existing 4-item history", ylim=(0, None))
        ax.grid(alpha=0.2)
        ax.legend(loc="center right", fontsize=8)
        fig.savefig(args.directory / "memory-trend.png", dpi=160)
        plt.close(fig)
    print(path)
    for name, data in phases.items():
        tail = data["last60Seconds"]
        print(name, json.dumps({"spanSeconds": data["wholePhase"]["observedSpanSeconds"], "tail": tail}, ensure_ascii=False))


if __name__ == "__main__":
    main()
