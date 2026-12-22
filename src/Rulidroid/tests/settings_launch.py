"""Split one Android 17 Settings launch per logcat/framestats pair into phases."""

import argparse
import csv
import re
import sys
from pathlib import Path


def frame_rows(block):
    profile = block.split("---PROFILEDATA---")
    if len(profile) < 3:
        return iter(())
    return csv.DictReader(profile[1].strip().splitlines())


def first_frames(path, window):
    # The previous Settings window may also be in the dump. Keep the first
    # frame of the new window even if HWUI excludes it from jank statistics.
    windows = path.read_text(encoding="utf-8").split("Window: ")[1:]
    blocks = [block for block in windows if block.partition("\n")[0].strip() == window]
    if len(blocks) != 1:
        raise ValueError(f"expected one window {window}, got {len(blocks)}")
    frames = frame_rows(blocks[0])
    first = next(frames, None)
    if not first:
        raise ValueError(f"no frames for {window}")
    # A tap can leave the list drawing in the same frame as SubSettings.
    # Match both the timeline ID and target time, never just the nearest row.
    homepage = {"com.android.settings/com.android.settings.Settings",
                "com.android.settings/com.android.settings.homepage.SettingsHomepageActivity"}
    shared = []
    vsync_id = int(first.get("FrameTimelineVsyncId") or 0)
    if window not in homepage and vsync_id > 0 and first.get("IntendedVsync"):
        for block in windows:
            if block.partition("\n")[0].strip() in homepage:
                shared.extend(
                    row for row in frame_rows(block)
                    if row.get("FrameTimelineVsyncId") == first["FrameTimelineVsyncId"]
                    and row.get("IntendedVsync") == first["IntendedVsync"])
    return first, next(frames, None), shared[0] if len(shared) == 1 else None


def analyze(path):
    # logcat -v monotonic -v usec and gfxinfo share the guest's monotonic clock.
    rows = []
    for line in path.read_text(encoding="utf-8").splitlines():
        match = re.match(r"^\s*(\d+\.\d+)\s+(\d+)\s+(\d+)\s+\w\s+(\w+)\s*: (.*)", line)
        if match:
            time, pid, tid, tag, message = match.groups()
            rows.append((float(time) * 1000, pid, tid, tag, message))

    def event(tag, prefix):
        found = [row for row in rows if row[3] == tag and row[4].startswith(prefix)]
        if len(found) != 1:
            raise ValueError(f"expected one {tag} {prefix}, got {len(found)}")
        return found[0]

    launches = [r for r in rows if r[3] == "wm_activity_launch_time"
                and ",com.android.settings/" in r[4]]
    if len(launches) != 1:
        raise ValueError(f"expected one Settings launch, got {len(launches)}")
    end, _, _, _, data = launches[0]
    user, token, component, android_ms = data.strip("[]").split(",")
    prefix = f"[{user},{token},"
    start = event("wm_create_activity", prefix)[0]
    restart = event("wm_restart_activity", prefix)[0]
    created, pid, tid, _, data = event("wm_on_create_called", f"[{token},")
    _, activity, _, duration = data.strip("[]").split(",")
    resumed = event("wm_on_resume_called", f"[{token},{activity},")[0]
    create = created - int(duration)
    window = "com.android.settings/" + activity
    first, following, homepage = first_frames(path.with_suffix(".gfx"), window)
    keys = ("PerformTraversalsStart", "DrawStart", "SyncQueued", "SwapBuffers", "FrameCompleted")
    layout, draw, sync, swap, complete = (int(first[key]) / 1e6 for key in keys)
    second = [int(following[key]) / 1e6 for key in keys[:2]] if following else None
    points = [start, restart, create, created, resumed, layout, draw, sync, swap, complete, end]
    if points != sorted(points):
        raise ValueError("events or frame out of order, check window and clock")
    if second and not draw <= second[0] <= second[1]:
        raise ValueError("second frame incomplete or out of order")

    main = [(t, tag, msg) for t, p, th, tag, msg in rows if (p, th) == (pid, tid)]
    switches = [(t, msg.split()[-1]) for t, tag, msg in main if create <= t < created
                and tag == "SettingsActivity" and msg.startswith("Switching to fragment ")]
    result = dict(run=path.stem, component=component,
                  fragment=switches[0][1] if len(switches) == 1 else None,
                  android_ms=int(android_ms), observed_ms=round(end - start, 3))
    names = ("to_restart", "to_create", "create", "start_resume", "to_traversal",
             "traversal", "draw_record", "sync_issue", "swap_complete", "to_launch_event")
    for name, a, b in zip(names, points, points[1:]):
        result[name + "_ms"] = round(b - a, 3)

    # These optional landmarks fall outside or overlap the ten phases.
    inputs = [t for t, _, _, tag, msg in rows if t < start and tag == "input_interaction"
              and " com.android.settings/" in msg]
    focus = [t for t, tag, msg in main if t >= complete and tag == "input_focus"
             and msg == "ViewRootImpl focus=true for " + window]
    result["input_to_start_ms"] = round(start - inputs[0], 3) if len(inputs) == 1 else None
    result["launch_to_focus_ms"] = round(focus[0] - end, 3) if len(focus) == 1 else None
    result["create_to_fragment_ms"] = (round(switches[0][0] - create, 3)
                                       if len(switches) == 1 else None)
    # Traversal of the next frame may already be in progress at the launch event.
    result["second_traversal_ms"] = round(second[1] - second[0], 3) if second else None
    result["launch_to_second_draw_ms"] = round(second[1] - end, 3) if second else None

    # ActivityThread and PartnerConfigHelper can both log the same failed lookup.
    warnings = [t for t, tag, msg in main if tag == "PartnerConfigHelper"
                and msg == "Method isSuwUseModalDialogEnabled is unknown"]
    result["theme_to_frame"] = sum(start <= t < complete for t in warnings)
    result["theme_create"] = sum(create <= t < created for t in warnings)
    result["theme_start_resume"] = sum(created <= t < resumed for t in warnings)
    result["theme_traversal"] = sum(layout <= t < draw for t in warnings)
    result["theme_frame_to_focus"] = (sum(complete <= t < focus[0] for t in warnings)
                                      if len(focus) == 1 else None)
    result["theme_second_traversal"] = (sum(second[0] <= t < second[1] for t in warnings)
                                        if second else None)

    # The first frame can target a vsync scheduled before creation finished.
    intended = int(first.get("IntendedVsync") or 0)
    interval = int(first.get("FrameInterval") or 0)
    result["frame_interval_ms"] = round(interval / 1e6, 6) if interval > 0 else None
    result["intended_vsync_from_create_end_ms"] = (
        round(intended / 1e6 - created, 3) if intended > 0 else None)
    home_draw = int(homepage.get("DrawStart") or 0) if homepage else 0
    result["homepage_minus_target_draw_ms"] = (
        round(home_draw / 1e6 - draw, 3) if home_draw > 0 and intended > 0 else None)

    # Use the log timestamps for both endpoints. Android's reported launch
    # duration can start at a different instant than wm_create_activity.
    result["start_to_focus_ms"] = round(focus[0] - start, 3) if len(focus) == 1 else None
    # Only the part of the second traversal after the launch event and
    # before focus can contribute to the remaining wait.
    result["second_traversal_in_focus_wait_ms"] = (
        round(max(0, min(second[1], focus[0]) - max(second[0], end)), 3)
        if second and len(focus) == 1 else None)
    return result


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("logs", type=Path, nargs="+", help="one .log and matching .gfx per launch")
    writer = None
    for path in parser.parse_args().logs:
        try:
            result = analyze(path)
        except (OSError, ValueError, KeyError, TypeError, csv.Error) as exc:
            parser.error(f"{path}: {exc}")
        if writer is None:
            writer = csv.DictWriter(sys.stdout, fieldnames=result, lineterminator="\n")
            writer.writeheader()
        writer.writerow(result)
