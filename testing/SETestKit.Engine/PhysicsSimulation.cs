using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;
using BepuUtilities.Memory;
using VRageMath;
using BoundingBox = VRageMath.BoundingBox;
using Matrix = VRageMath.Matrix;
using Quaternion = VRageMath.Quaternion;
using Vector3 = VRageMath.Vector3;
using Vector4 = VRageMath.Vector4;
using NumVector3 = System.Numerics.Vector3;
using NumQuaternion = System.Numerics.Quaternion;

namespace SETestKit.Testing
{
    /// <summary>BepuPhysics 2.4.0 world simulation, contact callbacks, and break-off collision damage.</summary>
    public static unsafe partial class Physics
    {
        sealed class ContactListener
        {
            public IntPtr At;
            public Action<IntPtr, IntPtr> OnContact;
            public Action<IntPtr, IntPtr> OnCollisionAdded;
            public Action<IntPtr, IntPtr> OnCollisionRemoved;
            public int Limit;
        }

        sealed class BreakOffExtension
        {
            public IntPtr At;
            public Func<IntPtr, IntPtr, uint, IntPtr, int> BreakLogic;
            public Func<IntPtr, IntPtr, bool> BreakParts;
            public readonly Dictionary<IntPtr, float> Thresholds = new Dictionary<IntPtr, float>();
        }

        sealed class VoxelCellStatic
        {
            public StaticHandle Handle;
            public TypedIndex ShapeIndex;
            public IntPtr SyncedMesh;
            public int SyncedVersion;
            public Vector3 SyncedPosition;
        }

        sealed class SimBodyRecord
        {
            public bool InSim;
            public bool IsStatic;
            public BodyHandle BodyHandle;
            public StaticHandle StaticHandle;
            public TypedIndex ShapeIndex;
            public bool HasShape;
            public uint[] ChildKeys = Array.Empty<uint>();
            public IntPtr SyncedShape;
            public int SyncedShapeVersion;
            public Motion SyncedKind;
            public Vector3 SyncedCenterOfMass;
            public float SyncedMass;
            public Matrix SyncedInertia;
            public Vector3 PreStepVelocity;
            public Vector3 PreStepSpin;
        }

        struct FrameContact
        {
            public Body BodyA;
            public Body BodyB;
            public Vector3 Position;
            public Vector3 Normal;
            public float Depth;
            public uint ShapeKeyA;
            public uint ShapeKeyB;
            public float EstimatedImpulse;
            public float Friction;
            public float Restitution;
        }

        sealed class SimulationState
        {
            public WorldState World;
            public BufferPool Pool;
            public Simulation Sim;
            public readonly Dictionary<int, Body> ByBodyHandle = new Dictionary<int, Body>();
            public readonly Dictionary<int, Body> ByStaticHandle = new Dictionary<int, Body>();
            public readonly Dictionary<(CollidableReference, CollidableReference), (int, int)> ChildIndices = new Dictionary<(CollidableReference, CollidableReference), (int, int)>();
            public readonly List<FrameContact> FrameContacts = new List<FrameContact>();
            public float CurrentDt = 1f / 60f;
            public bool InContactCallback;

            public Body FindBody(CollidableReference reference)
            {
                Body body;
                if (reference.Mobility == CollidableMobility.Static)
                    return ByStaticHandle.TryGetValue(reference.StaticHandle.Value, out body) ? body : null;
                return ByBodyHandle.TryGetValue(reference.BodyHandle.Value, out body) ? body : null;
            }
        }

        static readonly ConcurrentDictionary<IntPtr, ContactListener> ContactListeners = new ConcurrentDictionary<IntPtr, ContactListener>();
        static readonly ConcurrentDictionary<IntPtr, BreakOffExtension> BreakOffExtensions = new ConcurrentDictionary<IntPtr, BreakOffExtension>();

        static SimulationState EnsureSimulation(WorldState world)
        {
            if (world.Simulation != null)
                return world.Simulation;
            var state = new SimulationState
            {
                World = world,
                Pool = new BufferPool(),
            };
            state.Sim = Simulation.Create(
                state.Pool,
                new NarrowPhaseCallbacks { State = state },
                new PoseIntegratorCallbacks { State = state },
                new SolveDescription(8, 1));
            world.Simulation = state;
            return state;
        }

        static void DisposeSimulation(WorldState world)
        {
            SimulationState state = world.Simulation;
            if (state == null)
                return;
            ClearAllConstraintHandles(world);
            for (int i = 0; i < world.Bodies.Count; i++)
            {
                Body body = world.Bodies[i];
                if (body.VoxelStatics != null)
                    body.VoxelStatics.Clear();
                if (body.Sim != null)
                    body.Sim.InSim = false;
            }
            state.Sim.Dispose();
            state.Pool.Clear();
            state.ByBodyHandle.Clear();
            state.ByStaticHandle.Clear();
            world.Simulation = null;
        }

        static void ClearVoxelStatics(SimulationState state, Body body)
        {
            if (body.VoxelStatics == null || body.VoxelStatics.Count == 0)
                return;
            if (state != null)
            {
                foreach (VoxelCellStatic cell in body.VoxelStatics.Values)
                {
                    state.ByStaticHandle.Remove(cell.Handle.Value);
                    if (state.Sim.Statics.StaticExists(cell.Handle))
                        state.Sim.Statics.Remove(cell.Handle);
                    state.Sim.Shapes.RecursivelyRemoveAndDispose(cell.ShapeIndex, state.Pool);
                }
            }
            body.VoxelStatics.Clear();
        }

        static void RemoveFromSimulation(WorldState world, Body body)
        {
            SimulationState state = world.Simulation;
            ClearVoxelStatics(state, body);
            SimBodyRecord sim = body.Sim;
            if (state == null || sim == null || !sim.InSim)
                return;
            DetachConstraintsForBody(world, state, body);
            if (sim.IsStatic)
            {
                state.ByStaticHandle.Remove(sim.StaticHandle.Value);
                if (state.Sim.Statics.StaticExists(sim.StaticHandle))
                    state.Sim.Statics.Remove(sim.StaticHandle);
            }
            else
            {
                state.ByBodyHandle.Remove(sim.BodyHandle.Value);
                if (state.Sim.Bodies.BodyExists(sim.BodyHandle))
                    state.Sim.Bodies.Remove(sim.BodyHandle);
            }
            if (sim.HasShape)
            {
                state.Sim.Shapes.RecursivelyRemoveAndDispose(sim.ShapeIndex, state.Pool);
                sim.HasShape = false;
                sim.ShapeIndex = default(TypedIndex);
            }
            sim.InSim = false;
        }

        static NumVector3 ToNum(Vector3 v) { return new NumVector3(v.X, v.Y, v.Z); }
        static Vector3 FromNum(NumVector3 v) { return new Vector3(v.X, v.Y, v.Z); }
        static NumQuaternion ToNum(Quaternion q)
        {
            float lenSq = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
            if (lenSq < 1e-10f)
                return NumQuaternion.Identity;
            float inv = 1f / (float)Math.Sqrt(lenSq);
            return new NumQuaternion(q.X * inv, q.Y * inv, q.Z * inv, q.W * inv);
        }
        static Quaternion FromNum(NumQuaternion q) { return new Quaternion(q.X, q.Y, q.Z, q.W); }

        static RigidPose BodyPoseToBepu(Body body, bool useCenterOfMass)
        {
            Quaternion turn = body.Turn;
            if (turn.LengthSquared() < 1e-10f)
                turn = Quaternion.Identity;
            else
                turn = Quaternion.Normalize(turn);
            Vector3 pos = useCenterOfMass ? body.Position + Vector3.Transform(body.CenterOfMass, turn) : body.Position;
            return new RigidPose(ToNum(pos), ToNum(turn));
        }

        static BodyInertia ComputeBepuInertia(Body body)
        {
            float mass = body.Mass > 1e-4f ? body.Mass : 1f;
            if (body.Kind == Motion.Character)
                return new BodyInertia { InverseMass = 1f / mass };
            Matrix inverse = Inverse(body.Inertia);
            // Guard against degenerate or negative diagonal inertia tensors.
            if (inverse.M11 <= 1e-12f || inverse.M22 <= 1e-12f || inverse.M33 <= 1e-12f || float.IsNaN(inverse.M11))
            {
                float diag = 1f / Math.Max(mass, 1f);
                return new BodyInertia
                {
                    InverseMass = 1f / mass,
                    InverseInertiaTensor = new Symmetric3x3 { XX = diag, YY = diag, ZZ = diag },
                };
            }
            return new BodyInertia
            {
                InverseMass = 1f / mass,
                InverseInertiaTensor = new Symmetric3x3
                {
                    XX = inverse.M11,
                    YX = inverse.M12,
                    YY = inverse.M22,
                    ZX = inverse.M13,
                    ZY = inverse.M23,
                    ZZ = inverse.M33,
                },
            };
        }

        static bool TryBuildBepuMesh(SimulationState state, MeshShape meshShape, out TypedIndex shapeIndex)
        {
            shapeIndex = default(TypedIndex);
            if (meshShape == null || meshShape.Vertices == null || meshShape.Indices == null || meshShape.Indices.Length < 3)
                return false;
            Vector3[] verts = meshShape.Vertices;
            int[] indices = meshShape.Indices;
            int maxTris = indices.Length / 3;
            var valid = new List<Triangle>(maxTris);
            for (int t = 0; t < maxTris; t++)
            {
                int i0 = indices[t * 3];
                int i1 = indices[t * 3 + 1];
                int i2 = indices[t * 3 + 2];
                if ((uint)i0 >= (uint)verts.Length || (uint)i1 >= (uint)verts.Length || (uint)i2 >= (uint)verts.Length)
                    continue;
                NumVector3 a = ToNum(verts[i0]);
                NumVector3 b = ToNum(verts[i1]);
                NumVector3 c = ToNum(verts[i2]);
                if (NumVector3.Cross(b - a, c - a).LengthSquared() < 1e-10f)
                    continue;
                valid.Add(new Triangle(a, b, c));
            }
            if (valid.Count == 0)
                return false;
            state.Pool.Take<Triangle>(valid.Count, out var buffer);
            for (int i = 0; i < valid.Count; i++)
                buffer[i] = valid[i];
            var mesh = new BepuPhysics.Collidables.Mesh(buffer, NumVector3.One, state.Pool);
            shapeIndex = state.Sim.Shapes.Add(mesh);
            return true;
        }

        static TypedIndex BuildBepuShape(SimulationState state, Body body, bool shiftByCenterOfMass, out bool hasShape, out uint[] childKeys)
        {
            hasShape = false;
            childKeys = Array.Empty<uint>();
            Shape shape;
            if (!Shapes.TryGetValue(body.Shape, out shape))
                return default(TypedIndex);
            if (shape is MeshShape meshShape && !shiftByCenterOfMass)
            {
                if (TryBuildBepuMesh(state, meshShape, out TypedIndex meshIndex))
                {
                    hasShape = true;
                    return meshIndex;
                }
                return default(TypedIndex);
            }
            Primitive[] primitives = shape.GetPrimitives();
            if (primitives.Length == 0)
                return default(TypedIndex);

            Vector3 shift = shiftByCenterOfMass ? -body.CenterOfMass : Vector3.Zero;
            var builder = new CompoundBuilder(state.Pool, state.Sim.Shapes, primitives.Length);
            var keys = new List<uint>(primitives.Length);

            for (int i = 0; i < primitives.Length; i++)
            {
                ref Primitive prim = ref primitives[i];
                if (AddPrimitiveToBuilder(state, ref builder, in prim, shift))
                    keys.Add(prim.ShapeKey);
            }

            if (keys.Count == 0)
            {
                builder.Dispose();
                return default(TypedIndex);
            }

            childKeys = keys.ToArray();
            if (builder.Children.Count == 1 && builder.Children[0].LocalPose.Position.LengthSquared() < 1e-8f &&
                Math.Abs(builder.Children[0].LocalPose.Orientation.W) > 0.999999f)
            {
                TypedIndex single = builder.Children[0].ShapeIndex;
                builder.Dispose();
                hasShape = true;
                return single;
            }

            builder.BuildKinematicCompound(out var children);
            builder.Dispose();
            hasShape = true;
            if (children.Length > 8)
                return state.Sim.Shapes.Add(new BigCompound(children, state.Sim.Shapes, state.Pool));
            return state.Sim.Shapes.Add(new Compound(children));
        }

        static bool AddPrimitiveToBuilder(SimulationState state, ref CompoundBuilder builder, in Primitive prim, Vector3 shift)
        {
            Vector3 scale = new Vector3(prim.Transform.Right.Length(), prim.Transform.Up.Length(), prim.Transform.Forward.Length());
            scale = Vector3.Max(scale, new Vector3(0.01f));
            Matrix normalized = Matrix.Normalize(prim.Transform);
            Quaternion rotation = Quaternion.CreateFromRotationMatrix(normalized);
            Vector3 translation = prim.Transform.Translation;
            float uniformScale = Math.Max(scale.X, Math.Max(scale.Y, scale.Z));

            if (prim.Kind == ShapeType.Box)
            {
                Vector3 half = Vector3.Max(prim.HalfExtents * scale, new Vector3(0.005f));
                var box = new BepuPhysics.Collidables.Box(half.X * 2f, half.Y * 2f, half.Z * 2f);
                builder.Add(box, new RigidPose(ToNum(translation + shift), ToNum(rotation)), 1f);
                return true;
            }
            if (prim.Kind == ShapeType.Sphere)
            {
                float radius = Math.Max(prim.Radius * uniformScale, 0.005f);
                builder.Add(new BepuPhysics.Collidables.Sphere(radius), new RigidPose(ToNum(translation + shift), NumQuaternion.Identity), 1f);
                return true;
            }
            if (prim.Kind == ShapeType.Capsule || prim.Kind == ShapeType.Cylinder)
            {
                Vector3 a = Vector3.Transform(prim.PointA, prim.Transform) + shift;
                Vector3 b = Vector3.Transform(prim.PointB, prim.Transform) + shift;
                Vector3 mid = (a + b) * 0.5f;
                Vector3 axis = b - a;
                float length = axis.Length();
                float radius = Math.Max(prim.Radius * uniformScale, 0.005f);
                Quaternion align = length > 1e-5f ? RotationFromUpTo(axis / length) : Quaternion.Identity;
                if (prim.Kind == ShapeType.Capsule)
                    builder.Add(new BepuPhysics.Collidables.Capsule(radius, Math.Max(length, 1e-3f)), new RigidPose(ToNum(mid), ToNum(align)), 1f);
                else
                    builder.Add(new BepuPhysics.Collidables.Cylinder(radius, Math.Max(length, 0.01f)), new RigidPose(ToNum(mid), ToNum(align)), 1f);
                return true;
            }
            if (prim.Kind == ShapeType.ConvexVertices && prim.Vertices != null && prim.Vertices.Length >= 4)
            {
                var points = new NumVector3[prim.Vertices.Length];
                for (int i = 0; i < prim.Vertices.Length; i++)
                    points[i] = ToNum(Vector3.Transform(prim.Vertices[i], prim.Transform) + shift);
                try
                {
                    var hull = new ConvexHull(points, state.Pool, out NumVector3 hullCenter);
                    if (hull.FaceToVertexIndicesStart.Length > 0)
                    {
                        builder.Add(hull, new RigidPose(hullCenter, NumQuaternion.Identity), 1f);
                        return true;
                    }
                    hull.Dispose(state.Pool);
                }
                catch
                {
                    // Fall back to bounding box below if vertices are degenerate or coplanar.
                }
                Vector3 boxCenter = prim.Bounds.Center + shift;
                Vector3 boxHalf = Vector3.Max(prim.Bounds.HalfExtents, new Vector3(0.01f));
                builder.Add(new BepuPhysics.Collidables.Box(boxHalf.X * 2f, boxHalf.Y * 2f, boxHalf.Z * 2f), new RigidPose(ToNum(boxCenter), NumQuaternion.Identity), 1f);
                return true;
            }
            return false;
        }

        static Quaternion RotationFromUpTo(Vector3 target)
        {
            float dot = Vector3.Dot(Vector3.Up, target);
            if (dot > 0.99999f)
                return Quaternion.Identity;
            if (dot < -0.99999f)
                return Quaternion.CreateFromAxisAngle(Vector3.UnitX, VRageMath.MathHelper.Pi);
            Vector3 axis = Vector3.Cross(Vector3.Up, target);
            float s = (float)Math.Sqrt((1f + dot) * 2f);
            return Quaternion.Normalize(new Quaternion(axis.X / s, axis.Y / s, axis.Z / s, s * 0.5f));
        }

        static void SyncBodyToSimulation(SimulationState state, Body body)
        {
            if (IsPhantomBody(body))
            {
                RemoveFromSimulation(state.World, body);
                return;
            }
            SimBodyRecord sim = body.Sim;
            if (sim == null)
                body.Sim = sim = new SimBodyRecord();

            Shape shape;
            bool hasRegisteredShape = Shapes.TryGetValue(body.Shape, out shape);
            if (hasRegisteredShape && shape is UniformGridShape)
            {
                // Terrain triangles are added per cell by SyncUniformGridBodies; only add a shapeless kinematic anchor when constrained (e.g. landing gear).
                bool wantAnchor = body.ConstraintCount > 0;
                if (!wantAnchor)
                {
                    if (sim.InSim)
                    {
                        DetachConstraintsForBody(state.World, state, body);
                        state.ByBodyHandle.Remove(sim.BodyHandle.Value);
                        if (state.Sim.Bodies.BodyExists(sim.BodyHandle))
                            state.Sim.Bodies.Remove(sim.BodyHandle);
                        sim.InSim = false;
                    }
                    return;
                }
                RigidPose anchorPose = BodyPoseToBepu(body, true);
                if (!sim.InSim || sim.IsStatic)
                {
                    if (sim.InSim)
                    {
                        state.ByStaticHandle.Remove(sim.StaticHandle.Value);
                        if (state.Sim.Statics.StaticExists(sim.StaticHandle))
                            state.Sim.Statics.Remove(sim.StaticHandle);
                    }
                    var desc = BodyDescription.CreateKinematic(anchorPose, default(BodyVelocity), new CollidableDescription(), new BodyActivityDescription(-1f));
                    sim.BodyHandle = state.Sim.Bodies.Add(desc);
                    state.ByBodyHandle[sim.BodyHandle.Value] = body;
                    sim.IsStatic = false;
                    sim.HasShape = false;
                    sim.InSim = true;
                }
                else
                {
                    BodyReference anchorRef = state.Sim.Bodies.GetBodyReference(sim.BodyHandle);
                    anchorRef.Pose = anchorPose;
                    anchorRef.Velocity = default(BodyVelocity);
                    if (!anchorRef.Awake)
                        anchorRef.Awake = true;
                }
                return;
            }
            int shapeVersion = hasRegisteredShape ? shape.ComputeVersion() : 0;
            bool wantStatic = body.Kind == Motion.Fixed && body.ConstraintCount == 0;
            bool wantKinematic = body.Kind == Motion.Keyframed || (body.Kind == Motion.Fixed && body.ConstraintCount > 0);
            bool needRebuild = !sim.InSim
                || sim.IsStatic != wantStatic
                || sim.SyncedKind != body.Kind
                || sim.SyncedShape != body.Shape
                || sim.SyncedShapeVersion != shapeVersion
                || (!wantStatic && sim.SyncedCenterOfMass != body.CenterOfMass);

            if (needRebuild)
            {
                RemoveFromSimulation(state.World, body);
                bool hasShape;
                uint[] childKeys;
                TypedIndex shapeIndex = BuildBepuShape(state, body, !wantStatic, out hasShape, out childKeys);
                sim.ShapeIndex = shapeIndex;
                sim.HasShape = hasShape;
                sim.ChildKeys = childKeys;
                sim.IsStatic = wantStatic;
                sim.SyncedKind = body.Kind;
                sim.SyncedShape = body.Shape;
                sim.SyncedShapeVersion = shapeVersion;
                sim.SyncedCenterOfMass = body.CenterOfMass;
                sim.SyncedMass = body.Mass;
                sim.SyncedInertia = body.Inertia;

                RigidPose pose = BodyPoseToBepu(body, !wantStatic);
                if (wantStatic)
                {
                    if (!hasShape)
                        return;
                    sim.StaticHandle = state.Sim.Statics.Add(new StaticDescription(pose, shapeIndex));
                    state.ByStaticHandle[sim.StaticHandle.Value] = body;
                    sim.InSim = true;
                    return;
                }

                var velocity = body.Kind == Motion.Fixed ? default(BodyVelocity) : new BodyVelocity(ToNum(body.Velocity), ToNum(body.Spin));
                var collidable = hasShape ? new CollidableDescription(shapeIndex, 0.1f) : new CollidableDescription();
                var activity = new BodyActivityDescription(-1f);
                BodyDescription desc = wantKinematic
                    ? BodyDescription.CreateKinematic(pose, velocity, collidable, activity)
                    : BodyDescription.CreateDynamic(pose, velocity, ComputeBepuInertia(body), collidable, activity);
                sim.BodyHandle = state.Sim.Bodies.Add(desc);
                state.ByBodyHandle[sim.BodyHandle.Value] = body;
                sim.InSim = true;
                return;
            }

            if (sim.IsStatic)
            {
                StaticReference staticRef = state.Sim.Statics.GetStaticReference(sim.StaticHandle);
                RigidPose pose = BodyPoseToBepu(body, false);
                if (NumVector3.DistanceSquared(staticRef.Pose.Position, pose.Position) > 1e-10f ||
                    Math.Abs(NumQuaternion.Dot(staticRef.Pose.Orientation, pose.Orientation)) < 0.999999f)
                {
                    staticRef.Pose = pose;
                    staticRef.UpdateBounds();
                }
                return;
            }

            BodyReference bodyRef = state.Sim.Bodies.GetBodyReference(sim.BodyHandle);
            if (!wantKinematic && (sim.SyncedMass != body.Mass || sim.SyncedInertia != body.Inertia))
            {
                bodyRef.LocalInertia = ComputeBepuInertia(body);
                sim.SyncedMass = body.Mass;
                sim.SyncedInertia = body.Inertia;
            }
            bodyRef.Pose = BodyPoseToBepu(body, true);
            bodyRef.Velocity = body.Kind == Motion.Fixed ? default(BodyVelocity) : new BodyVelocity(ToNum(body.Velocity), ToNum(body.Spin));
            if ((body.Active || body.ConstraintCount > 0) && !bodyRef.Awake)
                bodyRef.Awake = true;
        }

        static void SyncUniformGridBodies(SimulationState state, Body[] snapshot, float dt)
        {
            for (int v = 0; v < snapshot.Length; v++)
            {
                Body voxelBody = snapshot[v];
                Shape voxelShape;
                if (!Shapes.TryGetValue(voxelBody.Shape, out voxelShape) || !(voxelShape is UniformGridShape grid))
                    continue;
                if (voxelBody.Sim == null)
                    voxelBody.Sim = new SimBodyRecord();

                Matrix voxelMatrix = voxelBody.Matrix;
                RigidPose voxelPose = BodyPoseToBepu(voxelBody, false);
                bool versionChanged = voxelBody.Sim.SyncedShapeVersion != grid.Version;

                if (voxelBody.VoxelStatics != null && voxelBody.VoxelStatics.Count > 0)
                {
                    if (versionChanged)
                    {
                        List<Vector3I> stale = null;
                        lock (grid)
                        {
                            foreach (KeyValuePair<Vector3I, VoxelCellStatic> pair in voxelBody.VoxelStatics)
                            {
                                IntPtr currentMesh;
                                int currentVer;
                                grid.CellVersions.TryGetValue(pair.Key, out currentVer);
                                if (!grid.Children.TryGetValue(pair.Key, out currentMesh) ||
                                    currentMesh == IntPtr.Zero ||
                                    currentMesh != pair.Value.SyncedMesh ||
                                    currentVer != pair.Value.SyncedVersion)
                                {
                                    if (stale == null)
                                        stale = new List<Vector3I>();
                                    stale.Add(pair.Key);
                                }
                            }
                        }
                        if (stale != null)
                        {
                            for (int s = 0; s < stale.Count; s++)
                            {
                                Vector3I cell = stale[s];
                                VoxelCellStatic entry = voxelBody.VoxelStatics[cell];
                                state.ByStaticHandle.Remove(entry.Handle.Value);
                                if (state.Sim.Statics.StaticExists(entry.Handle))
                                    state.Sim.Statics.Remove(entry.Handle);
                                state.Sim.Shapes.RecursivelyRemoveAndDispose(entry.ShapeIndex, state.Pool);
                                voxelBody.VoxelStatics.Remove(cell);
                            }
                        }
                    }

                    foreach (VoxelCellStatic entry in voxelBody.VoxelStatics.Values)
                    {
                        if (Vector3.DistanceSquared(entry.SyncedPosition, voxelBody.Position) > 1e-8f)
                        {
                            StaticReference staticRef = state.Sim.Statics.GetStaticReference(entry.Handle);
                            staticRef.Pose = voxelPose;
                            staticRef.UpdateBounds();
                            entry.SyncedPosition = voxelBody.Position;
                        }
                    }
                }

                BoundingBox voxelWorldBounds = WorldBoundsOf(grid, voxelMatrix);
                Matrix invVoxel = Matrix.Invert(voxelMatrix);
                CollisionFilter worldFilter = FilterOfWorld(state.World.At);

                for (int m = 0; m < snapshot.Length; m++)
                {
                    Body mover = snapshot[m];
                    if (!mover.Moves || IsPhantomBody(mover))
                        continue;
                    if (worldFilter != null && !worldFilter.CanCollide(voxelBody.Filter, mover.Filter))
                        continue;
                    Shape moverShape;
                    if (!Shapes.TryGetValue(mover.Shape, out moverShape) || moverShape is UniformGridShape)
                        continue;

                    BoundingBox moverBounds = WorldBoundsOf(moverShape, mover.Matrix);
                    Vector3 travel = mover.Velocity * dt;
                    moverBounds.Min = Vector3.Min(moverBounds.Min, moverBounds.Min + travel) - new Vector3(0.5f);
                    moverBounds.Max = Vector3.Max(moverBounds.Max, moverBounds.Max + travel) + new Vector3(0.5f);
                    if (!voxelWorldBounds.Intersects(moverBounds))
                        continue;

                    BoundingBox localBounds = TransformBounds(moverBounds, invVoxel);
                    Vector3I minCell, maxCell;
                    if (!TryCellRangeForLocalBounds(grid, localBounds, out minCell, out maxCell))
                        continue;

                    int spanX = maxCell.X - minCell.X + 1;
                    int spanY = maxCell.Y - minCell.Y + 1;
                    int spanZ = maxCell.Z - minCell.Z + 1;
                    if ((long)spanX * spanY * spanZ > 512)
                    {
                        Vector3I center = (minCell + maxCell) / 2;
                        minCell = ClampCell(grid, center - new Vector3I(3));
                        maxCell = ClampCell(grid, center + new Vector3I(3));
                    }

                    EnsureUniformGridRange(grid, minCell, maxCell);

                    for (int z = minCell.Z; z <= maxCell.Z; z++)
                    {
                        for (int y = minCell.Y; y <= maxCell.Y; y++)
                        {
                            for (int x = minCell.X; x <= maxCell.X; x++)
                            {
                                Vector3I cell = new Vector3I(x, y, z);
                                IntPtr meshPtr;
                                int cellVer;
                                lock (grid)
                                {
                                    if (!grid.Children.TryGetValue(cell, out meshPtr) || meshPtr == IntPtr.Zero)
                                        continue;
                                    grid.CellVersions.TryGetValue(cell, out cellVer);
                                    grid.HitCount++;
                                }
                                if (voxelBody.VoxelStatics == null)
                                    voxelBody.VoxelStatics = new Dictionary<Vector3I, VoxelCellStatic>();
                                VoxelCellStatic existing;
                                if (voxelBody.VoxelStatics.TryGetValue(cell, out existing) &&
                                    existing.SyncedMesh == meshPtr && existing.SyncedVersion == cellVer)
                                    continue;

                                if (existing != null)
                                {
                                    state.ByStaticHandle.Remove(existing.Handle.Value);
                                    if (state.Sim.Statics.StaticExists(existing.Handle))
                                        state.Sim.Statics.Remove(existing.Handle);
                                    state.Sim.Shapes.RecursivelyRemoveAndDispose(existing.ShapeIndex, state.Pool);
                                    voxelBody.VoxelStatics.Remove(cell);
                                }

                                Shape childShape;
                                if (!Shapes.TryGetValue(meshPtr, out childShape) || !(childShape is MeshShape meshShape))
                                    continue;
                                TypedIndex meshIndex;
                                if (!TryBuildBepuMesh(state, meshShape, out meshIndex))
                                    continue;
                                StaticHandle handle = state.Sim.Statics.Add(new StaticDescription(voxelPose, meshIndex));
                                state.ByStaticHandle[handle.Value] = voxelBody;
                                voxelBody.VoxelStatics[cell] = new VoxelCellStatic
                                {
                                    Handle = handle,
                                    ShapeIndex = meshIndex,
                                    SyncedMesh = meshPtr,
                                    SyncedVersion = cellVer,
                                    SyncedPosition = voxelBody.Position,
                                };
                            }
                        }
                    }

                    if (versionChanged && mover.Sim != null && mover.Sim.InSim && !mover.Sim.IsStatic && state.Sim.Bodies.BodyExists(mover.Sim.BodyHandle))
                    {
                        BodyReference moverRef = state.Sim.Bodies.GetBodyReference(mover.Sim.BodyHandle);
                        if (!moverRef.Awake)
                            moverRef.Awake = true;
                        mover.Activate(true);
                    }
                }

                voxelBody.Sim.SyncedShapeVersion = grid.Version;
            }
        }

        static void StepSimulation(WorldState world, float dt)
        {
            if (dt <= 0f)
                return;
            SimulationState state = EnsureSimulation(world);
            state.CurrentDt = dt;
            state.FrameContacts.Clear();
            state.ChildIndices.Clear();

            // Synchronize game-side changes into BepuPhysics and snapshot pre-step velocities.
            int count = world.Bodies.Count;
            var snapshot = new Body[count];
            world.Bodies.CopyTo(snapshot);
            for (int i = 0; i < count; i++)
            {
                Body body = snapshot[i];
                SyncBodyToSimulation(state, body);
                if (body.Sim != null)
                {
                    body.Sim.PreStepVelocity = body.Velocity;
                    body.Sim.PreStepSpin = body.Spin;
                }
            }

            SyncUniformGridBodies(state, snapshot, dt);
            SyncConstraintsToSimulation(world, state);

            state.Sim.Timestep(dt);

            // Dispatch collision damage while bodies still hold their pre-collision impact velocities.
            var postVelocities = new Dictionary<Body, (Vector3 Linear, Vector3 Angular)>();
            for (int i = 0; i < count; i++)
            {
                Body body = snapshot[i];
                SimBodyRecord sim = body.Sim;
                if (sim == null || !sim.InSim || sim.IsStatic || !state.Sim.Bodies.BodyExists(sim.BodyHandle))
                    continue;
                BodyReference bodyRef = state.Sim.Bodies.GetBodyReference(sim.BodyHandle);
                postVelocities[body] = (FromNum(bodyRef.Velocity.Linear), FromNum(bodyRef.Velocity.Angular));
                body.Velocity = sim.PreStepVelocity;
                body.Spin = sim.PreStepSpin;
            }

            DispatchBreakOffContacts(world, state);

            // Write post-step poses and clamped velocities back to Havok memory layout,
            // preserving any impulses applied inside break-off callbacks.
            for (int i = 0; i < count; i++)
            {
                Body body = snapshot[i];
                SimBodyRecord sim = body.Sim;
                if (sim == null || !sim.InSim || sim.IsStatic || body.Kind == Motion.Fixed)
                    continue;
                if (!state.Sim.Bodies.BodyExists(sim.BodyHandle))
                    continue;
                BodyReference bodyRef = state.Sim.Bodies.GetBodyReference(sim.BodyHandle);
                var solved = postVelocities[body];
                Vector3 deltaLin = body.Velocity - sim.PreStepVelocity;
                Vector3 deltaAng = body.Spin - sim.PreStepSpin;
                Vector3 linear = solved.Linear + deltaLin;
                Vector3 angular = solved.Angular + deltaAng;
                if (body.Moves)
                {
                    linear = Vector3.ClampToSphere(linear, body.MaxLinear);
                    angular = Vector3.ClampToSphere(angular, body.MaxAngular);
                    bodyRef.Velocity = new BodyVelocity(ToNum(linear), ToNum(angular));
                }
                body.Velocity = linear;
                body.Spin = angular;
                Quaternion turn = Quaternion.Normalize(FromNum(bodyRef.Pose.Orientation));
                body.Turn = turn;
                Matrix m = Matrix.CreateFromQuaternion(turn);
                m.Translation = FromNum(bodyRef.Pose.Position) - Vector3.Transform(body.CenterOfMass, m);
                body.Place(m);
            }

            UpdateConstraintRuntime(world);
        }

        // ---- BepuPhysics callbacks

        struct PoseIntegratorCallbacks : IPoseIntegratorCallbacks
        {
            public SimulationState State;

            public AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
            public bool AllowSubstepsForUnconstrainedBodies => false;
            public bool IntegrateVelocityForKinematics => false;

            public void Initialize(Simulation simulation) { }
            public void PrepareForIntegration(float dt) { }

            public void IntegrateVelocity(System.Numerics.Vector<int> bodyIndices, Vector3Wide position, QuaternionWide orientation, BodyInertiaWide localInertia, System.Numerics.Vector<int> integrationMask, int workerIndex, System.Numerics.Vector<float> dt, ref BodyVelocityWide velocity)
            {
                ref var handles = ref State.Sim.Bodies.ActiveSet.IndexToHandle;
                for (int lane = 0; lane < System.Numerics.Vector<int>.Count; lane++)
                {
                    if (integrationMask[lane] == 0)
                        continue;
                    int bodyIndex = bodyIndices[lane];
                    BodyHandle handle = handles[bodyIndex];
                    Body body;
                    if (!State.ByBodyHandle.TryGetValue(handle.Value, out body) || !body.Moves)
                        continue;
                    float step = dt[lane];
                    Vector3 lin = new Vector3(velocity.Linear.X[lane], velocity.Linear.Y[lane], velocity.Linear.Z[lane]);
                    Vector3 ang = new Vector3(velocity.Angular.X[lane], velocity.Angular.Y[lane], velocity.Angular.Z[lane]);
                    if (body.GravityAction != IntPtr.Zero)
                        lin += HkRigidBody_GetGravity(body.GravityAction) * step;
                    float linDamp = Math.Max(0f, 1f - body.LinearDamping * step);
                    float angDamp = Math.Max(0f, 1f - body.AngularDamping * step);
                    lin *= linDamp;
                    ang *= angDamp;
                    Unsafe.Add(ref Unsafe.As<System.Numerics.Vector<float>, float>(ref velocity.Linear.X), lane) = lin.X;
                    Unsafe.Add(ref Unsafe.As<System.Numerics.Vector<float>, float>(ref velocity.Linear.Y), lane) = lin.Y;
                    Unsafe.Add(ref Unsafe.As<System.Numerics.Vector<float>, float>(ref velocity.Linear.Z), lane) = lin.Z;
                    Unsafe.Add(ref Unsafe.As<System.Numerics.Vector<float>, float>(ref velocity.Angular.X), lane) = ang.X;
                    Unsafe.Add(ref Unsafe.As<System.Numerics.Vector<float>, float>(ref velocity.Angular.Y), lane) = ang.Y;
                    Unsafe.Add(ref Unsafe.As<System.Numerics.Vector<float>, float>(ref velocity.Angular.Z), lane) = ang.Z;
                }
            }
        }

        struct NarrowPhaseCallbacks : INarrowPhaseCallbacks
        {
            public SimulationState State;

            public void Initialize(Simulation simulation) { }
            public void Dispose() { }

            public bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float speculativeMargin)
            {
                if (a.Mobility != CollidableMobility.Dynamic && b.Mobility != CollidableMobility.Dynamic)
                    return false;
                Body bodyA = State.FindBody(a);
                Body bodyB = State.FindBody(b);
                if (bodyA == null || bodyB == null)
                    return false;
                CollisionFilter filter = FilterOfWorld(State.World.At);
                if (filter != null && !filter.CanCollide(bodyA.Filter, bodyB.Filter))
                    return false;
                return true;
            }

            public bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB)
            {
                return true;
            }

            public bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB, ref ConvexContactManifold manifold)
            {
                if (manifold.Count > 0)
                    State.ChildIndices[(pair.A, pair.B)] = (childIndexA, childIndexB);
                return true;
            }

            public bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold, out PairMaterialProperties pairMaterial) where TManifold : unmanaged, IContactManifold<TManifold>
            {
                Body bodyA = State.FindBody(pair.A);
                Body bodyB = State.FindBody(pair.B);
                float friction = bodyA != null && bodyB != null ? (float)Math.Sqrt(Math.Max(0f, bodyA.Friction * bodyB.Friction)) : 0.5f;
                float restitution = bodyA != null && bodyB != null ? (float)Math.Sqrt(Math.Max(0f, bodyA.Restitution * bodyB.Restitution)) : 0.2f;
                pairMaterial = new PairMaterialProperties
                {
                    FrictionCoefficient = friction,
                    MaximumRecoveryVelocity = 4f,
                    SpringSettings = new SpringSettings(30f, 1f),
                };

                if (bodyA == null || bodyB == null || manifold.Count == 0)
                    return true;

                RigidPose poseA = pair.A.Mobility == CollidableMobility.Static
                    ? State.Sim.Statics.GetStaticReference(pair.A.StaticHandle).Pose
                    : State.Sim.Bodies.GetBodyReference(pair.A.BodyHandle).Pose;

                (int childA, int childB) children;
                State.ChildIndices.TryGetValue((pair.A, pair.B), out children);
                uint keyA = bodyA.Sim != null && children.childA < bodyA.Sim.ChildKeys.Length ? bodyA.Sim.ChildKeys[children.childA] : uint.MaxValue;
                uint keyB = bodyB.Sim != null && children.childB < bodyB.Sim.ChildKeys.Length ? bodyB.Sim.ChildKeys[children.childB] : uint.MaxValue;

                bool disabled = false;
                int contactCount = manifold.Count;
                for (int i = 0; i < contactCount; i++)
                {
                    manifold.GetContact(i, out NumVector3 offset, out NumVector3 normal, out float depth, out int featureId);
                    if (depth < -0.02f)
                        continue;

                    Vector3 worldPos = FromNum(poseA.Position + offset);
                    Vector3 worldNormal = FromNum(normal);
                    if (worldNormal.LengthSquared() < 1e-8f)
                        worldNormal = Vector3.Up;
                    else
                        worldNormal.Normalize();

                    float sepVel = SeparatingVelocityAlong(bodyA, bodyB, worldPos, worldNormal);
                    float effMass = EffectiveNormalMass(bodyA, bodyB);
                    float estImpulse = Math.Max(0f, -sepVel) * effMass * (1f + restitution);

                    float contactFriction = friction;
                    float contactRestitution = restitution;
                    bool contactDisabled = false;

                    DispatchContactListeners(State, bodyA, bodyB, worldPos, worldNormal, depth, sepVel, keyA, keyB, (ushort)featureId,
                        i == 0, i == contactCount - 1, ref contactFriction, ref contactRestitution, ref contactDisabled);

                    if (contactDisabled)
                        disabled = true;
                    pairMaterial.FrictionCoefficient = contactFriction;

                    State.FrameContacts.Add(new FrameContact
                    {
                        BodyA = bodyA,
                        BodyB = bodyB,
                        Position = worldPos,
                        Normal = worldNormal,
                        Depth = depth,
                        ShapeKeyA = keyA,
                        ShapeKeyB = keyB,
                        EstimatedImpulse = estImpulse,
                        Friction = contactFriction,
                        Restitution = contactRestitution,
                    });
                }

                return !disabled;
            }
        }

        static Vector3 PointVelocity(Body body, Vector3 worldPos)
        {
            if (body.Kind == Motion.Fixed)
                return Vector3.Zero;
            return body.Velocity + Vector3.Cross(body.Spin, worldPos - Center(body));
        }

        static float SeparatingVelocityAlong(Body bodyA, Body bodyB, Vector3 worldPos, Vector3 normalFromBToA)
        {
            return Vector3.Dot(PointVelocity(bodyA, worldPos) - PointVelocity(bodyB, worldPos), normalFromBToA);
        }

        static float EffectiveNormalMass(Body bodyA, Body bodyB)
        {
            float invA = bodyA.Moves && bodyA.Mass > 0f ? 1f / bodyA.Mass : 0f;
            float invB = bodyB.Moves && bodyB.Mass > 0f ? 1f / bodyB.Mass : 0f;
            float sum = invA + invB;
            return sum > 1e-12f ? 1f / sum : 0f;
        }

        // ---- Havok contact event & properties memory layout

        [StructLayout(LayoutKind.Explicit, Pack = 1, Size = 32)]
        struct ContactPointMemory
        {
            [FieldOffset(0)] public Vector3 Position;
            [FieldOffset(16)] public Vector3 Normal;
            [FieldOffset(28)] public float Distance;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct ContactPropertiesMemory
        {
            public uint UserData;
            public float Friction;
            public float Restitution;
            public float MaxImpulse;
            public float MaxImpulsePerStep;
            public float ImpulseApplied;
            public byte IsDisabled;
            public byte IsNew;
        }

        [StructLayout(LayoutKind.Explicit, Pack = 1, Size = 72)]
        struct ContactEventMemory
        {
            [FieldOffset(0)] public IntPtr BodyA;
            [FieldOffset(8)] public IntPtr BodyB;
            [FieldOffset(16)] public float* SeparatingVelocityPtr;
            [FieldOffset(24)] public IntPtr PropertiesPtr;
            [FieldOffset(32)] public IntPtr ContactPointPtr;
            [FieldOffset(40)] public int EventType;
            [FieldOffset(44)] public byte FiringFull;
            [FieldOffset(45)] public byte FirstFull;
            [FieldOffset(46)] public byte LastFull;
            [FieldOffset(48)] public int Source;
            [FieldOffset(52)] public uint ShapeKeyA;
            [FieldOffset(56)] public uint ShapeKeyB;
            [FieldOffset(60)] public ushort ContactPointId;
            [FieldOffset(64)] public float SeparatingVelocityValue;
        }

        static void DispatchContactListeners(SimulationState state, Body bodyA, Body bodyB, Vector3 position, Vector3 normal, float depth, float separatingVelocity,
            uint keyA, uint keyB, ushort id, bool first, bool last, ref float friction, ref float restitution, ref bool disabled)
        {
            if (state.InContactCallback)
                return;
            state.InContactCallback = true;
            try
            {
                FireForBody(bodyA, 0, bodyA, bodyB, position, normal, depth, separatingVelocity, keyA, keyB, id, first, last, ref friction, ref restitution, ref disabled);
                FireForBody(bodyB, 1, bodyA, bodyB, position, normal, depth, separatingVelocity, keyA, keyB, id, first, last, ref friction, ref restitution, ref disabled);
            }
            finally
            {
                state.InContactCallback = false;
            }
        }

        static void FireForBody(Body target, int source, Body bodyA, Body bodyB, Vector3 position, Vector3 normal, float depth, float separatingVelocity,
            uint keyA, uint keyB, ushort id, bool first, bool last, ref float friction, ref float restitution, ref bool disabled)
        {
            if (target.ContactListeners.Count == 0)
                return;
            for (int i = 0; i < target.ContactListeners.Count; i++)
            {
                ContactListener listener = target.ContactListeners[i];
                if (listener.OnContact == null)
                    continue;
                ContactPointMemory point = new ContactPointMemory { Position = position, Normal = normal, Distance = -depth };
                ContactPropertiesMemory props = new ContactPropertiesMemory
                {
                    Friction = friction,
                    Restitution = restitution,
                    MaxImpulse = float.MaxValue,
                    MaxImpulsePerStep = float.MaxValue,
                    IsNew = 1,
                };
                ContactEventMemory ev = new ContactEventMemory
                {
                    BodyA = bodyA.At,
                    BodyB = bodyB.At,
                    PropertiesPtr = (IntPtr)(&props),
                    ContactPointPtr = (IntPtr)(&point),
                    EventType = 2, // Manifold
                    FiringFull = 1,
                    FirstFull = first ? (byte)1 : (byte)0,
                    LastFull = last ? (byte)1 : (byte)0,
                    Source = source,
                    ShapeKeyA = keyA,
                    ShapeKeyB = keyB,
                    ContactPointId = id,
                    SeparatingVelocityValue = separatingVelocity,
                };
                ev.SeparatingVelocityPtr = &ev.SeparatingVelocityValue;
                listener.OnContact(listener.At, (IntPtr)(&ev));
                friction = props.Friction;
                restitution = props.Restitution;
                if (props.IsDisabled != 0)
                    disabled = true;
            }
        }

        // ---- break-off parts damage dispatch

        struct BreakOffPointRecord
        {
            public IntPtr CollidingBody;
            public IntPtr ContactPoint;
            public IntPtr Properties;
            public float BreakingImpulse;
            public float ContactPointDirection;
            public uint BrokenShapeKey;
            public bool IsContact;
        }

        sealed class BreakOffBatch
        {
            public readonly List<BreakOffPointRecord> Points = new List<BreakOffPointRecord>();
        }

        static readonly ConcurrentDictionary<IntPtr, BreakOffBatch> ActiveBreakOffBatches = new ConcurrentDictionary<IntPtr, BreakOffBatch>();

        static void DispatchBreakOffContacts(WorldState world, SimulationState state)
        {
            BreakOffExtension ext = world.BreakOff;
            if (ext == null || ext.BreakParts == null || state.FrameContacts.Count == 0)
                return;

            var bestByPair = new Dictionary<(Body Target, Body Other), (FrameContact Contact, uint Key, float Direction)>();
            var pairOrder = new List<(Body Target, Body Other)>();
            for (int i = 0; i < state.FrameContacts.Count; i++)
            {
                FrameContact contact = state.FrameContacts[i];
                if (contact.EstimatedImpulse <= 0f)
                    continue;
                ConsiderBreakOff(ext, bestByPair, pairOrder, contact.BodyA, contact.BodyB, contact, contact.ShapeKeyA, 1f);
                ConsiderBreakOff(ext, bestByPair, pairOrder, contact.BodyB, contact.BodyA, contact, contact.ShapeKeyB, -1f);
            }

            if (pairOrder.Count == 0)
                return;

            var byBody = new Dictionary<Body, List<(FrameContact Contact, Body Other, uint Key, float Direction)>>();
            var bodyOrder = new List<Body>();
            for (int i = 0; i < pairOrder.Count; i++)
            {
                var key = pairOrder[i];
                var value = bestByPair[key];
                List<(FrameContact, Body, uint, float)> list;
                if (!byBody.TryGetValue(key.Target, out list))
                {
                    byBody[key.Target] = list = new List<(FrameContact, Body, uint, float)>();
                    bodyOrder.Add(key.Target);
                }
                list.Add((value.Contact, key.Other, value.Key, value.Direction));
            }

            IntPtr batchHandle = Memory.New();
            for (int b = 0; b < bodyOrder.Count; b++)
            {
                Body target = bodyOrder[b];
                var list = byBody[target];
                var batch = new BreakOffBatch();
                var pointMemories = new ContactPointMemory[list.Count];
                var propMemories = new ContactPropertiesMemory[list.Count];
                fixed (ContactPointMemory* pointBase = pointMemories)
                fixed (ContactPropertiesMemory* propBase = propMemories)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var item = list[i];
                        pointBase[i] = new ContactPointMemory
                        {
                            Position = item.Contact.Position,
                            Normal = item.Contact.Normal,
                            Distance = -item.Contact.Depth,
                        };
                        propBase[i] = new ContactPropertiesMemory
                        {
                            Friction = item.Contact.Friction,
                            Restitution = item.Contact.Restitution,
                            ImpulseApplied = item.Contact.EstimatedImpulse,
                        };
                        batch.Points.Add(new BreakOffPointRecord
                        {
                            CollidingBody = item.Other.At,
                            ContactPoint = (IntPtr)(pointBase + i),
                            Properties = (IntPtr)(propBase + i),
                            BreakingImpulse = item.Contact.EstimatedImpulse,
                            ContactPointDirection = item.Direction,
                            BrokenShapeKey = item.Key,
                            IsContact = true,
                        });
                    }
                    ActiveBreakOffBatches[batchHandle] = batch;
                    try
                    {
                        ext.BreakParts(target.At, batchHandle);
                    }
                    finally
                    {
                        ActiveBreakOffBatches.TryRemove(batchHandle, out _);
                    }
                }
            }
        }

        static void ConsiderBreakOff(BreakOffExtension ext,
            Dictionary<(Body, Body), (FrameContact Contact, uint Key, float Direction)> bestByPair,
            List<(Body, Body)> pairOrder,
            Body target, Body other, FrameContact contact, uint key, float direction)
        {
            float limit;
            if (!ext.Thresholds.TryGetValue(target.At, out limit))
                return;
            if (ext.BreakLogic != null)
            {
                float maxImpulse = limit;
                int logic = ext.BreakLogic(target.At, other.At, key, (IntPtr)(&maxImpulse));
                if (logic == 2) // DoNotBreakOff
                    return;
                if (logic == 3) // UseLimit
                    limit = maxImpulse;
                else if (logic == 1) // BreakOff unconditionally
                    limit = 0f;
            }
            if (contact.EstimatedImpulse < limit)
                return;
            var pairKey = (target, other);
            (FrameContact Contact, uint Key, float Direction) current;
            if (!bestByPair.TryGetValue(pairKey, out current))
            {
                bestByPair[pairKey] = (contact, key, direction);
                pairOrder.Add(pairKey);
            }
            else if (contact.EstimatedImpulse > current.Contact.EstimatedImpulse)
            {
                bestByPair[pairKey] = (contact, key, direction);
            }
        }

        // ---- native contact & break-off methods

        public static IntPtr HkContactListener_Create(Delegate onContact, Delegate collisionAdded, Delegate collisionRemoved, int callbackLimit)
        {
            var listener = new ContactListener
            {
                At = Memory.New(),
                OnContact = BindTwoPointers(onContact),
                OnCollisionAdded = BindTwoPointers(collisionAdded),
                OnCollisionRemoved = BindTwoPointers(collisionRemoved),
                Limit = callbackLimit,
            };
            ContactListeners[listener.At] = listener;
            return listener.At;
        }

        public static void HkContactListener_SetCallbackLimit(IntPtr instance, int value)
        {
            ContactListener listener;
            if (ContactListeners.TryGetValue(instance, out listener))
                listener.Limit = value;
        }

        public static void HkEntity_SetContactListener(IntPtr instance, IntPtr listenerHandle, bool value)
        {
            Body body;
            ContactListener listener;
            if (!Bodies.TryGetValue(instance, out body) || !ContactListeners.TryGetValue(listenerHandle, out listener))
                return;
            if (value)
            {
                if (!body.ContactListeners.Contains(listener))
                    body.ContactListeners.Add(listener);
            }
            else
            {
                body.ContactListeners.Remove(listener);
            }
            body.ContactPointCallbackEnabled = body.ContactListeners.Count > 0;
        }

        public static void HkCollisionEvent_GetOffsets(out int bodyPointerOffset) { bodyPointerOffset = 0; }
        public static int HkCollisionEvent_GetSource(IntPtr instance) { return ((ContactEventMemory*)instance)->Source; }
        public static IntPtr HkCollisionEvent_GetRigidBody(IntPtr instance, int bodyIndex) { return bodyIndex == 0 ? ((ContactEventMemory*)instance)->BodyA : ((ContactEventMemory*)instance)->BodyB; }
        public static IntPtr HkCollisionEvent_GetBodyA(IntPtr instance) { return ((ContactEventMemory*)instance)->BodyA; }
        public static IntPtr HkCollisionEvent_GetBodyB(IntPtr instance) { return ((ContactEventMemory*)instance)->BodyB; }
        public static int HkCollisionEvent_GetContactPointCount(IntPtr instance) { return 1; }
        public static void HkCollisionEvent_Disable(IntPtr instance) { ((ContactPropertiesMemory*)((ContactEventMemory*)instance)->PropertiesPtr)->IsDisabled = 1; }
        public static IntPtr HkCollisionEvent_GetContactPointPropertiesAt(IntPtr instance, int index) { return ((ContactEventMemory*)instance)->PropertiesPtr; }

        public static void HkContactPointEvent_GetFieldOffsets(out int separatingVelocityOffset, out int typeOffset, out int propertiesOffset, out int contactPointOffset,
            out int firingCallbacksForFullManifoldOffset, out int firstCallbackForFullManifoldOffset, out int lastCallbackForFullManifoldOffset)
        {
            separatingVelocityOffset = 16;
            propertiesOffset = 24;
            contactPointOffset = 32;
            typeOffset = 40;
            firingCallbacksForFullManifoldOffset = 44;
            firstCallbackForFullManifoldOffset = 45;
            lastCallbackForFullManifoldOffset = 46;
        }

        public static IntPtr HkContactPointEvent_GetBase(IntPtr instance) { return instance; }
        public static bool HkContactPointEvent_IsToi(IntPtr instance) { return ((ContactEventMemory*)instance)->EventType == 0; }
        public static float HkContactPointEvent_GetSeparatingVelocity(IntPtr instance) { return ((ContactEventMemory*)instance)->SeparatingVelocityValue; }
        public static void HkContactPointEvent_SetSeparatingVelocity(IntPtr instance, float value) { ((ContactEventMemory*)instance)->SeparatingVelocityValue = value; }
        public static int HkContactPointEvent_GetEventType(IntPtr instance) { return ((ContactEventMemory*)instance)->EventType; }
        public static IntPtr HkContactPointEvent_GetContactPoint(IntPtr instance) { return ((ContactEventMemory*)instance)->ContactPointPtr; }
        public static IntPtr HkContactPointEvent_GetContactProperties(IntPtr instance) { return ((ContactEventMemory*)instance)->PropertiesPtr; }
        public static bool HkContactPointEvent_GetFiringCallbacksForFullManifold(IntPtr instance) { return ((ContactEventMemory*)instance)->FiringFull != 0; }
        public static bool HkContactPointEvent_GetFirstCallbackForFullManifold(IntPtr instance) { return ((ContactEventMemory*)instance)->FirstFull != 0; }
        public static bool HkContactPointEvent_GetLastCallbackForFullManifold(IntPtr instance) { return ((ContactEventMemory*)instance)->LastFull != 0; }
        public static ushort HkContactPointEvent_GetContactPointId(IntPtr instance) { return ((ContactEventMemory*)instance)->ContactPointId; }
        public static uint HkContactPointEvent_GetShapeKey(IntPtr instance, int bodyIdx) { return bodyIdx == 0 ? ((ContactEventMemory*)instance)->ShapeKeyA : ((ContactEventMemory*)instance)->ShapeKeyB; }
        public static uint HkContactPointEvent_GetShapeKeyWithShapeID(IntPtr instance, int bodyIdx, int shapeIdx) { return shapeIdx == 0 ? HkContactPointEvent_GetShapeKey(instance, bodyIdx) : uint.MaxValue; }

        public static Vector3 HkContactPoint_GetPosition(IntPtr instance) { return ((ContactPointMemory*)instance)->Position; }
        public static void HkContactPoint_SetPosition(IntPtr instance, Vector3 value) { ((ContactPointMemory*)instance)->Position = value; }
        public static Vector3 HkContactPoint_GetNormal(IntPtr instance) { return ((ContactPointMemory*)instance)->Normal; }
        public static void HkContactPoint_SetNormal(IntPtr instance, Vector3 value) { ((ContactPointMemory*)instance)->Normal = value; }
        public static float HkContactPoint_GetDistance(IntPtr instance) { return ((ContactPointMemory*)instance)->Distance; }
        public static void HkContactPoint_SetDistance(IntPtr instance, float value) { ((ContactPointMemory*)instance)->Distance = value; }
        public static Vector4 HkContactPoint_GetNormalAndDistance(IntPtr instance) { var p = (ContactPointMemory*)instance; return new Vector4(p->Normal, p->Distance); }
        public static void HkContactPoint_SetNormalAndDistance(IntPtr instance, Vector4 value) { var p = (ContactPointMemory*)instance; p->Normal = new Vector3(value.X, value.Y, value.Z); p->Distance = value.W; }
        public static void HkContactPoint_Flip(IntPtr instance) { ((ContactPointMemory*)instance)->Normal = -((ContactPointMemory*)instance)->Normal; }

        public static void HkContactPointProperties_GetFieldOffsets(out int userDataOffset) { userDataOffset = 0; }
        public static float HkContactPointProperties_GetImpulseApplied(IntPtr instance) { return ((ContactPropertiesMemory*)instance)->ImpulseApplied; }
        public static bool HkContactPointProperties_WasUsed(IntPtr instance) { return ((ContactPropertiesMemory*)instance)->IsDisabled == 0; }
        public static float HkContactPointProperties_GetFriction(IntPtr instance) { return ((ContactPropertiesMemory*)instance)->Friction; }
        public static void HkContactPointProperties_SetFriction(IntPtr instance, float value) { ((ContactPropertiesMemory*)instance)->Friction = value; }
        public static float HkContactPointProperties_GetRestitution(IntPtr instance) { return ((ContactPropertiesMemory*)instance)->Restitution; }
        public static void HkContactPointProperties_SetRestitution(IntPtr instance, float value) { ((ContactPropertiesMemory*)instance)->Restitution = value; }
        public static float HkContactPointProperties_GetMaxImpulsePerStep(IntPtr instance) { return ((ContactPropertiesMemory*)instance)->MaxImpulsePerStep; }
        public static void HkContactPointProperties_SetMaxImpulsePerStep(IntPtr instance, float value) { ((ContactPropertiesMemory*)instance)->MaxImpulsePerStep = value; }
        public static float HkContactPointProperties_GetMaxImpulse(IntPtr instance) { return ((ContactPropertiesMemory*)instance)->MaxImpulse; }
        public static void HkContactPointProperties_SetMaxImpulse(IntPtr instance, float value) { ((ContactPropertiesMemory*)instance)->MaxImpulse = value; }
        public static bool HkContactPointProperties_GetIsDisabled(IntPtr instance) { return ((ContactPropertiesMemory*)instance)->IsDisabled != 0; }
        public static void HkContactPointProperties_SetIsDisabled(IntPtr instance, bool value) { ((ContactPropertiesMemory*)instance)->IsDisabled = value ? (byte)1 : (byte)0; }
        public static bool HkContactPointProperties_GetIsNew(IntPtr instance) { return ((ContactPropertiesMemory*)instance)->IsNew != 0; }
        public static void HkContactPointProperties_SetIsNew(IntPtr instance, bool value) { ((ContactPropertiesMemory*)instance)->IsNew = value ? (byte)1 : (byte)0; }
        public static uint HkContactPointProperties_GetUserData(IntPtr instance) { return ((ContactPropertiesMemory*)instance)->UserData; }
        public static void HkContactPointProperties_SetUserData(IntPtr instance, uint value) { ((ContactPropertiesMemory*)instance)->UserData = value; }

        public static IntPtr HkBreakOffPartsUtil_Create(Delegate breakLogicHandler, Delegate breakPartsHandler)
        {
            var ext = new BreakOffExtension
            {
                At = Memory.New(),
                BreakLogic = breakLogicHandler != null ? (Func<IntPtr, IntPtr, uint, IntPtr, int>)Delegate.CreateDelegate(typeof(Func<IntPtr, IntPtr, uint, IntPtr, int>), breakLogicHandler.Target, breakLogicHandler.Method) : null,
                BreakParts = breakPartsHandler != null ? (Func<IntPtr, IntPtr, bool>)Delegate.CreateDelegate(typeof(Func<IntPtr, IntPtr, bool>), breakPartsHandler.Target, breakPartsHandler.Method) : null,
            };
            BreakOffExtensions[ext.At] = ext;
            return ext.At;
        }

        public static void HkBreakOffPartsUtil_Release(IntPtr instance) { BreakOffExtensions.TryRemove(instance, out _); }

        public static void HkWorld_AddWorldExtension(IntPtr world, IntPtr extension)
        {
            BreakOffExtension ext;
            if (BreakOffExtensions.TryGetValue(extension, out ext))
                WorldOf(world).BreakOff = ext;
        }

        public static void HkBreakOffPartsUtil_MarkEntityBreakable(IntPtr instance, IntPtr entity, float maxImpulse)
        {
            BreakOffExtension ext;
            if (BreakOffExtensions.TryGetValue(instance, out ext))
                ext.Thresholds[entity] = maxImpulse;
        }

        public static void HkBreakOffPartsUtil_UnmarkEntityBreakable(IntPtr instance, IntPtr entity)
        {
            BreakOffExtension ext;
            if (BreakOffExtensions.TryGetValue(instance, out ext))
                ext.Thresholds.Remove(entity);
        }

        public static int HkBreakOffPoints_Count(IntPtr instance)
        {
            BreakOffBatch batch;
            return ActiveBreakOffBatches.TryGetValue(instance, out batch) ? batch.Points.Count : 0;
        }

        public static void HkBreakOffPoints_Get(IntPtr instance, int index, IntPtr outPointInfo)
        {
            BreakOffBatch batch;
            if (ActiveBreakOffBatches.TryGetValue(instance, out batch) && index >= 0 && index < batch.Points.Count)
                *(BreakOffPointRecord*)outPointInfo = batch.Points[index];
        }
    }
}
