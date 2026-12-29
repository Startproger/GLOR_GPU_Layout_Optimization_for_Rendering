# GLOR 1.2 (expFall)

Use the default 1.0 layout for production. The experimental Player flag `-glor12` tests tighter bounds for cells that fail the fixed 1.1 encoding. It allocates 40 bits across XYZ and counts the 28-byte header against savings. Cells retain 12-byte records if the error check fails or the header would cancel the savings.

GLOR renders vegetation and repeated static meshes with GPU instancing. The 1.0 release uses the same rendering and adaptive vegetation streaming as 0.9.5.

Launch a Windows DX12 Player with `-glor11` to enable 8/12-byte vegetation transforms. The compact path validates a 2 mm local position error limit per cell and includes its cell address table in the buffer size. Launch with `-glor10` to select the 12-byte control.

## Install

1. Open a Unity 6000.6 project with a URP or HDRP pipeline asset assigned.
2. In **Window → Package Management → Package Manager**, choose **Install package from tarball** and select the GLOR archive.
3. For Windows GPU-driven vegetation, select **Direct3D 12** in **Player → Other Settings → Rendering**. Restart the editor after switching its graphics API if needed.
4. GLOR prepares its shader variants on import and before player builds. Use **Tools → GLOR → Rebuild packed Lit shaders** to rebuild them manually.

The package installs both render pipeline dependencies at version 17.6. It was validated on Unity 6000.6.7f1 for Windows x64 with Direct3D 12. Package Manager installation is described in the [Unity manual](https://docs.unity3d.com/6000.0/Documentation/Manual/upm-ui-tarball.html).

## Try it in a scene

Use **Tools → GLOR → Create example field** with an active URP or HDRP asset. This creates 1,024 small instances near the origin. Point a MainCamera at the field and add a directional light if the scene has none. In the Scene view, the **GLOR** overlay switches between 1.0, older render modes and Unity instancing. A player uses **GLOR 1.0** by default. Launch with `-unity-native` or `-glor095` to select an alternative.

For a custom field, add **Vegetation Field** and assign a GLOR point data asset and species meshes with an opaque pipeline Lit material. Set a far mesh and LOD distance to enable model switching. Wind bend controls the maximum lateral bend relative to mesh height. Add **HiZ Occluders** to an opaque geometry hierarchy and link it to the field to enable GLOR occlusion culling. Use **Tools → GLOR → Bake streaming tiles for selected field** with a saved scene, then save the scene. The full field acts as a fallback while nearby tiles load. Rebuild the tiles after changing the point data.

For houses, rocks or decor, add **Static Object Batches** and assign the source roots. The original transforms remain in the scene. Unsupported renderers continue to use Unity's normal rendering path. For a scene-wide extended shadow preset, add **Pandazole Long Shadows** to the vegetation field and configure the distances in the Inspector.

## Point data format

Save as a little-endian `.bytes` file. Write the signed 32-bit magic `0x524F4C47`, cell count and point count. Each cell has three signed 32-bit integers (species, first point and count), then six 32-bit floats for local bounds center and size. Cell ranges should be contiguous, and the bounds should include the meshes at their maximum scale. After the cell records, each point has a local position as three 32-bit floats plus one unsigned 32-bit word. The low 8 bits store scale in steps of 1/64, and the next 16 bits store yaw in steps of 360°/65536. The high 8 bits are reserved.

Third-party demo assets stay in their test projects. The sample uses built-in Unity primitives.
