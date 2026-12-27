# GLOR — GPU Layout Optimization for Rendering

GLOR is a Unity research project on GPU data layout. The initial Time Ghost baseline uses the same scene geometry, vegetation records, culling, and camera route with Unity URP and HDRP.

The test project uses Unity 6000.6.7f1 and render pipeline packages 17.6.0. Use **Tools → GLOR** to open either variant with its matching pipeline.

This repository contains GLOR source code. Time Ghost assets, generated scenes and materials, and configured Unity pipeline assets remain in the local test project. The vegetation format stores spatial cells and 16-byte instance records. The baseline expands the records into transforms and submits them through Unity GPU instancing with each pipeline's native Lit shader.

Keep the camera route, resolution, vegetation selection, and shadow settings fixed when testing layout variants within a pipeline. Record GPU time and memory along with any layout update costs.

For GLOR 0.9.2, add the **Pandazole Long Shadows** component to the scene object with the Vegetation Field. Set the shadow distances for URP, HDRP and GLOR in its Inspector, then select **GLOR 0.9.2 (long shadows)**. The settings apply in Play mode and in a Player build.

To try GLOR 0.9.4, select a Vegetation Field in a saved scene, run **Tools → GLOR → Bake streaming tiles for selected field**, save, and choose **GLOR 0.9.4 (streaming)** in Play mode. Bake again after editing the vegetation data.
