bl_info = {
    "name": "Tool Hazard Blender Live Link",
    "author": "Tool Hazard",
    "version": (1, 0, 0),
    "blender": (3, 0, 0),
    "location": "View3D > Sidebar > Tool Hazard",
    "description": "Live TCP mesh editing link for Tool Hazard T-pose humanoids",
    "category": "Import-Export",
}

import bpy
import socket
import struct
import threading
import json
import os
import time

HOST = "127.0.0.1"
PORT = 47821
_lock = threading.Lock()
_state = {"connected": False, "live": True, "session": None, "last_error": "", "last_sync": ""}


def send_request(payload):
    data = json.dumps(payload, separators=(",", ":")).encode("utf-8")
    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.settimeout(5.0)
    sock.connect((HOST, PORT))
    sock.sendall(struct.pack("<I", len(data)) + data)
    header = sock.recv(4)
    if len(header) != 4:
        raise RuntimeError("Tool Hazard closed the live-link connection")
    length = struct.unpack("<I", header)[0]
    if length <= 0 or length > 64 * 1024 * 1024:
        raise RuntimeError("Invalid Tool Hazard live-link response")
    chunks = []
    received = 0
    while received < length:
        chunk = sock.recv(length - received)
        if not chunk:
            raise RuntimeError("Truncated Tool Hazard live-link response")
        chunks.append(chunk)
        received += len(chunk)
    sock.close()
    return json.loads(b"".join(chunks).decode("utf-8"))


def import_toolhazard_obj(filepath):
    """Import the Tool Hazard T-pose OBJ without Blender's native OBJ operator."""
    vertices = []
    normals = []
    uvs = []
    objects = []
    current = None
    with open(filepath, "r", encoding="utf-8", newline=None) as stream:
        for raw in stream:
            line = raw.strip()
            if not line:
                continue
            parts = line.split()
            if parts[0] == "v" and len(parts) >= 4:
                vertices.append(tuple(float(v) for v in parts[1:4]))
            elif parts[0] == "vn" and len(parts) >= 4:
                normals.append(tuple(float(v) for v in parts[1:4]))
            elif parts[0] == "vt" and len(parts) >= 3:
                uvs.append((float(parts[1]), float(parts[2])))
            elif parts[0] == "o":
                current = {"name": line[2:], "faces": []}
                objects.append(current)
            elif parts[0] == "f" and current is not None:
                face = []
                for item in parts[1:]:
                    indices = item.split("/")
                    vi = int(indices[0]) - 1
                    ti = int(indices[1]) - 1 if len(indices) > 1 and indices[1] else None
                    ni = int(indices[2]) - 1 if len(indices) > 2 and indices[2] else None
                    face.append((vi, ti, ni))
                current["faces"].append(face)

    for obj_data in objects:
        mesh_vertices = []
        used = set()
        for face in obj_data["faces"]:
            for vi, _ti, _ni in face:
                used.add(vi)
        vertex_map = {old: new for new, old in enumerate(sorted(used))}
        for old in sorted(used):
            mesh_vertices.append(vertices[old])

        face_indices = []
        for face in obj_data["faces"]:
            face_indices.append(tuple(vertex_map[corner[0]] for corner in face))

        mesh = bpy.data.meshes.new(obj_data["name"] + "_Mesh")
        mesh.from_pydata(mesh_vertices, [], face_indices)
        mesh.update()
        obj = bpy.data.objects.new(obj_data["name"], mesh)
        bpy.context.collection.objects.link(obj)

        if uvs:
            uv_layer = mesh.uv_layers.new(name="UVMap")
            loop_uv = {}
            for poly, source_face in zip(mesh.polygons, obj_data["faces"]):
                for loop_index, corner in zip(poly.loop_indices, source_face):
                    if corner[1] is not None:
                        uv_layer.data[loop_index].uv = uvs[corner[1]]


def export_toolhazard_obj(filepath):
    """Export Tool Hazard objects directly, preserving object names and triangle topology."""
    mesh_objects = [obj for obj in bpy.context.scene.objects if obj.type == "MESH" and obj.name.startswith("part_")]
    mesh_objects.sort(key=lambda obj: obj.name)
    with open(filepath, "w", encoding="utf-8", newline="\n") as stream:
        stream.write("# Tool Hazard Blender Live Link\n")
        vertex_offset = 1
        normal_offset = 1
        uv_offset = 1
        for obj in mesh_objects:
            stream.write("o " + obj.name + "\n")
            mesh = obj.to_mesh()
            mesh.calc_loop_triangles()
            uv_layer = mesh.uv_layers.active

            for vertex in mesh.vertices:
                world = obj.matrix_world @ vertex.co
                # The direct parser/importer shares the existing Tool Hazard Blender-space transform.
                stream.write("v %.9g %.9g %.9g\n" % (world.x * 1000.0, world.y * 1000.0, world.z * 1000.0))
            for polygon in mesh.polygons:
                normal = (obj.matrix_world.to_3x3() @ polygon.normal).normalized()
                stream.write("vn %.9g %.9g %.9g\n" % (normal.x, normal.y, normal.z))

            for triangle in mesh.loop_triangles:
                for loop_index in triangle.loops:
                    if uv_layer:
                        uv = uv_layer.data[loop_index].uv
                        stream.write("vt %.9g %.9g\n" % (uv.x, uv.y))
            for triangle in mesh.loop_triangles:
                stream.write("f")
                for local_index, loop_index in enumerate(triangle.loops):
                    vi = vertex_offset + mesh.loops[loop_index].vertex_index
                    ni = normal_offset + triangle.polygon_index
                    ti = uv_offset + sum(1 for _ in ())
                    if uv_layer:
                        ti = uv_offset
                        uv_offset += 1
                    else:
                        ti = 0
                    stream.write(" %d" % vi)
                    if ti:
                        stream.write("/%d" % ti)
                    else:
                        stream.write("/")
                    stream.write("/%d" % ni)
                stream.write("\n")

            vertex_offset += len(mesh.vertices)
            normal_offset += len(mesh.polygons)
            obj.to_mesh_clear()


def call_server(payload):
    try:
        response = send_request(payload)
        with _lock:
            _state["connected"] = response.get("type") != "error"
            if response.get("type") == "error":
                _state["last_error"] = response.get("message", "Tool Hazard rejected the request")
            else:
                _state["last_error"] = ""
        return response
    except Exception as exc:
        with _lock:
            _state["connected"] = False
            _state["last_error"] = str(exc)
        return {"type": "error", "message": str(exc)}


class TOOLHAZARD_OT_connect(bpy.types.Operator):
    bl_idname = "toolhazard.connect"
    bl_label = "Connect"

    def execute(self, context):
        response = call_server({"type": "handshake"})
        if response.get("type") == "error":
            self.report({"ERROR"}, response.get("message", "Connection failed"))
            return {"CANCELLED"}
        self.report({"INFO"}, "Connected to Tool Hazard")
        return {"FINISHED"}


class TOOLHAZARD_OT_get_session(bpy.types.Operator):
    bl_idname = "toolhazard.get_session"
    bl_label = "Get T-pose Session"

    def execute(self, context):
        response = call_server({"type": "get_session"})
        if response.get("type") == "error":
            self.report({"ERROR"}, response.get("message", "Session export failed"))
            return {"CANCELLED"}
        obj_path = response["obj"]
        bpy.ops.wm.read_factory_settings(use_empty=True)
        import_toolhazard_obj(obj_path)
        # Clear the importer-generated collection naming assumptions: objects retain
        # Tool Hazard's part_XX names and remain one-editable-object-per-native-part.
        with _lock:
            _state["session"] = response
        self.report({"INFO"}, "Loaded Tool Hazard T-pose session")
        return {"FINISHED"}


class TOOLHAZARD_OT_sync(bpy.types.Operator):
    bl_idname = "toolhazard.sync"
    bl_label = "Sync to Tool Hazard"

    def execute(self, context):
        session = _state.get("session")
        if not session:
            self.report({"ERROR"}, "Get a T-pose session first")
            return {"CANCELLED"}
        obj_path = os.path.splitext(session["obj"])[0] + "_edited.obj"
        export_toolhazard_obj(obj_path)
        response = call_server({"type": "sync_obj", "obj": obj_path})
        if response.get("type") == "error":
            self.report({"ERROR"}, response.get("message", "Sync failed"))
            return {"CANCELLED"}
        if response.get("type") == "paused":
            self.report({"INFO"}, "Live sync is paused")
            return {"FINISHED"}
        with _lock:
            _state["last_sync"] = time.strftime("%H:%M:%S")
        self.report({"INFO"}, "Synced to Tool Hazard")
        return {"FINISHED"}


class TOOLHAZARD_OT_pause_resume(bpy.types.Operator):
    bl_idname = "toolhazard.pause_resume"
    bl_label = "Pause/Resume Live Sync"

    def execute(self, context):
        live = context.scene.toolhazard_live
        response = call_server({"type": "pause" if live else "resume", "paused": live})
        if response.get("type") == "error":
            self.report({"ERROR"}, response.get("message", "Could not change live sync"))
            return {"CANCELLED"}
        context.scene.toolhazard_live = not live
        return {"FINISHED"}


class TOOLHAZARD_OT_toggle_live(bpy.types.Operator):
    bl_idname = "toolhazard.toggle_live"
    bl_label = "Enable/Disable Live Sync"

    def execute(self, context):
        context.scene.toolhazard_live = not context.scene.toolhazard_live
        payload = {"type": "pause" if not context.scene.toolhazard_live else "resume", "paused": not context.scene.toolhazard_live}
        response = call_server(payload)
        if response.get("type") == "error":
            self.report({"ERROR"}, response.get("message", "Could not change live sync"))
            return {"CANCELLED"}
        return {"FINISHED"}


class TOOLHAZARD_PT_panel(bpy.types.Panel):
    bl_label = "Tool Hazard"
    bl_idname = "TOOLHAZARD_PT_panel"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Tool Hazard"

    def draw(self, context):
        layout = self.layout
        row = layout.row(align=True)
        row.operator("toolhazard.connect", icon="PLUGIN")
        row.operator("toolhazard.get_session", icon="IMPORT")
        layout.separator()
        live = context.scene.toolhazard_live
        layout.prop(context.scene, "toolhazard_live", text="Live sync")
        layout.operator("toolhazard.sync", icon="EXPORT")
        layout.label(text="Connected: " + ("yes" if _state["connected"] else "no"))
        if _state["last_sync"]:
            layout.label(text="Last sync: " + _state["last_sync"])
        if _state["last_error"]:
            box = layout.box()
            box.label(text="Error:", icon="ERROR")
            box.label(text=_state["last_error"][:80])


_live_timer_registered = False
_live_last_export = 0.0
_live_pending = False


def live_sync_timer():
    global _live_last_export, _live_pending
    scene = bpy.context.scene
    if not getattr(scene, "toolhazard_live", False) or not _state.get("connected") or not _state.get("session"):
        return 0.25
    # Export and sync only when Blender objects have moved, changed topology, or
    # changed at a user-editing cadence. Topology changes are rejected by Tool Hazard.
    now = time.time()
    if now - _live_last_export < 0.35:
        return 0.25
    session = _state["session"]
    sig = []
    for obj in bpy.context.scene.objects:
        if obj.type == "MESH":
            sig.append((obj.name, tuple(v.co[:] for v in obj.data.vertices)))
    digest = repr(sig)
    if getattr(live_sync_timer, "digest", None) == digest:
        return 0.25
    live_sync_timer.digest = digest
    _live_last_export = now
    bpy.ops.toolhazard.sync()
    return 0.25


classes = (
    TOOLHAZARD_OT_connect,
    TOOLHAZARD_OT_get_session,
    TOOLHAZARD_OT_sync,
    TOOLHAZARD_OT_pause_resume,
    TOOLHAZARD_OT_toggle_live,
    TOOLHAZARD_PT_panel,
)


def register():
    for cls in classes:
        bpy.utils.register_class(cls)
    bpy.types.Scene.toolhazard_live = bpy.props.BoolProperty(name="Live Sync", default=True)
    global _live_timer_registered
    if not _live_timer_registered:
        bpy.app.timers.register(live_sync_timer, persistent=True)
        _live_timer_registered = True


def unregister():
    global _live_timer_registered
    if _live_timer_registered:
        try:
            bpy.app.timers.unregister(live_sync_timer)
        except Exception:
            pass
        _live_timer_registered = False
    for cls in reversed(classes):
        bpy.utils.unregister_class(cls)
    del bpy.types.Scene.toolhazard_live


if __name__ == "__main__":
    register()
