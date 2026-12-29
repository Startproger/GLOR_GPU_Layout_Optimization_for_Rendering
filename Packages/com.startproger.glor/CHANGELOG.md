# Changes

## 1.1.0 (expFall)

- Pandazole Waterfront showed under 1% change in average FPS in both pipelines and unchanged median process VRAM. HDRP process CPU time rose from 6.63 to 6.80 ms/frame. Keep 1.0 as the performance baseline.

- Opt-in 8/12-byte vegetation transforms with a 2 mm local position error limit. Each cell retains the 12-byte encoding when it exceeds that limit.
- The compact mode passes the cell and local instance index through the existing indirect visibility buffer.
- Generated project assets keep the package's compute and occluder shaders referenced in Player builds.

## 1.0.0

- Installable Unity Package Manager archive with runtime and editor assemblies.
- Shader generation for URP and HDRP, a render mode overlay, a generated example field and a streaming tile baker.
- GPU vegetation culling, Hi-Z, wind and adaptive tile residency from 0.9.5, plus instancing for supported static objects.
