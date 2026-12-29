# Changes

## 1.2.0 (expFall)

- Added optional adaptive bit widths and per-cell bounds for compact transforms.
- A single 1,153,427-instance stress pass per pipeline reduced the transform buffer from 9,802,476 bytes in 1.1 to 9,682,976 bytes. Compared with 1.0, FPS changed from 570.7 to 563.5 in URP and 257.4 to 255.9 in HDRP. Process CPU time increased in both pipelines. The default stays at 1.0.

## 1.1.0 (expFall)

- Pandazole Waterfront showed under 1% change in average FPS in both pipelines and unchanged median process VRAM. HDRP process CPU time rose from 6.63 to 6.80 ms/frame. Keep 1.0 as the performance baseline.

- Opt-in 8/12-byte vegetation transforms with a 2 mm local position error limit. Each cell retains the 12-byte encoding when it exceeds that limit.
- The compact mode passes the cell and local instance index through the existing indirect visibility buffer.
- Generated project assets keep the package's compute and occluder shaders referenced in Player builds.

## 1.0.0

- Installable Unity Package Manager archive with runtime and editor assemblies.
- Shader generation for URP and HDRP, a render mode overlay, a generated example field and a streaming tile baker.
- GPU vegetation culling, Hi-Z, wind and adaptive tile residency from 0.9.5, plus instancing for supported static objects.
