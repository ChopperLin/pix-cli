---
name: pix-gpu-frame
description: Investigate Windows PIX GPU captures with pix-cli. Use for a frame overview, anonymous resources, static shader evidence, target images, or a portable frame report.
---

Read the capture with `gpu.frame-overview --capture FILE`. Include the queue ID with every event. When a pre-2026 capture needs migration, use `capture.upgrade` with a new output file and keep both capture keys. Reuse the workspace for the following requests. Offline analysis uses a private desktop.

On another machine, read the recorded image with `gpu.screenshot-planes --capture FILE --png true`. This uses the capture document and needs no GPU replay. Compare capture and analysis GPU and driver separately. `gpu.replay-check` tests analysis startup. Verify an event-specific image with a resource read or target export. If resource recreation fails, the event index and recorded screenshot remain independent evidence. A compatible machine can run the exports and share the resulting frame report.

Pick representative draws or dispatches from the queue counts and candidate event keys. Use `gpu.events` to inspect ExecuteIndirect parent/child relationships and `gpu.indirect-args` when the actual argument buffer matters. Use an inclusive Global ID window with `gpu.frame-outline` to inspect bindings. The first and last segments of a window can continue beyond its boundaries. Marker hierarchy, command mix, attachments, formats and extents are evidence for a proposed stage name.

For an unnamed resource, filter `gpu.resources` by width, height, format, mip levels or flag. Follow its ID with `gpu.resource-edges`. State transitions and inherited bindings are references. An SRV, UAV, RTV or DSV is a candidate input or output. To find the code behind it, use `gpu.shader-index` with the same queue and range, then `gpu.shader-disassembly` at the representative Global ID. Read root DWORDs directly with `gpu.root-constants`.

For a bindless shader, `gpu.shader-access` correlates DXIL instruction lines with root DWORDs and keeps unresolved indices. Supply a matching `gpu.export-cpp` result through `--cpp-receipt` when export-based descriptor lookup is needed. That parser is pinned to PIX 2610.28. Distinguish instructions present in IL, descriptor references, and a dynamically observed access. A zero-group dispatch or an untaken branch can still have static evidence. Use `gpu.accessed-resources` only when dynamic evidence is needed. Record replay incompatibility or timeout explicitly. Treat fixture names such as ON and OFF as labels until the capture establishes what changed.

For a visual overview, select event/slot pairs supported by the queue and attachment evidence. `gpu.frame-report --capture FILE --targets GID:depth,GID:rtv0,...` collects the queue summary and the pixtool images. Use `--resource-id ID` and optional Global ID bounds for a resource table. The output directory contains `report.md`, `evidence.json` and relative PNGs. Check `imagesWritten` against `imagesRequested`; carry any per-image error through to the report. Separate observations, proposed stage names and remaining unknowns when interpreting the bundle.

To identify the presented color, trace the back buffer from Present through preceding copies and compositing draws. Check the target dimensions and compare its visible RGB channels with the recorded screenshot. A repeatable export establishes repeatability for that event and slot.
