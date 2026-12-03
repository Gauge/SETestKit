using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using VRageMath;

namespace SETestKit.Testing
{
    /// <summary>
    /// Stands in for the native physics library: bodies, shapes, collisions, constraints, queries, and phantoms.
    /// Each method has the name of the native function it replaces (see Natives).
    /// </summary>
    public static unsafe partial class Physics
    {
        // Where the wrapper reads a body's values directly from memory.
        const int UserData = 0, InWorld = 8, Island = 16, MotionType = 24, Transform = 32, Rotation = 96, Linear = 112, Angular = 128;

        enum Motion : byte { Dynamic = 1, Keyframed = 4, Fixed = 5, Character = 7 }

        sealed class Body
        {
            public IntPtr At, Shape, Island, GravityAction;
            public float Mass = 1, LinearDamping, AngularDamping, MaxLinear = 1000, MaxAngular = 100;
            public float Friction = 0.5f, Restitution = 0.4f;
            public Vector3 CenterOfMass;
            public Matrix Inertia = Matrix.Identity;
            public IntPtr World;
            public uint Filter;
            public bool ContactPointCallbackEnabled;
            public readonly List<IntPtr> Listeners = new List<IntPtr>();
            public readonly List<IntPtr> PhantomOverlaps = new List<IntPtr>();
            public readonly List<ContactListener> ContactListeners = new List<ContactListener>();
            public SimBodyRecord Sim;
            public Dictionary<Vector3I, VoxelCellStatic> VoxelStatics;
            public int ConstraintCount;
            public bool CharacterSupported;
            public Vector3 CharacterSupportNormal = Vector3.Up;
            public Vector3 CharacterGroundVelocity;
            public int CharacterState;
            public float CharacterSupportDistance = 0.1f;
            public float CharacterMaxSlope = 1.05f;
            public bool CharacterFlying;

            public ref Vector3 Velocity { get { return ref *(Vector3*)(At + Linear); } }
            public ref Vector3 Spin { get { return ref *(Vector3*)(At + Angular); } }
            public ref Quaternion Turn { get { return ref *(Quaternion*)(At + Rotation); } }
            public Motion Kind { get { return *(Motion*)(At + MotionType); } set { *(Motion*)(At + MotionType) = value; } }
            public bool Moves { get { return Kind != Motion.Fixed && Kind != Motion.Keyframed; } }

            public Vector3 Position { get { return *(Vector3*)(At + Transform + 48); } set { *(Vector3*)(At + Transform + 48) = value; } }

            public Matrix Matrix
            {
                get
                {
                    Matrix m = Matrix.CreateFromQuaternion(Turn);
                    m.Translation = Position;
                    return m;
                }
                set
                {
                    Turn = Quaternion.CreateFromRotationMatrix(value);
                    Place(value);
                }
            }

            public void Place(Matrix m)
            {
                m.M14 = m.M24 = m.M34 = 0;
                m.M44 = 1;
                *(Matrix*)(At + Transform) = m;
            }

            public bool Active { get { return *(int*)Island == 1; } }

            public void Activate(bool on)
            {
                on &= World != IntPtr.Zero && Kind != Motion.Fixed;
                if (on == Active)
                    return;
                *(int*)Island = on ? 1 : 0;
                foreach (IntPtr listener in Listeners.ToArray())
                    Memory.Get<Delegate>(listener, on ? "Activated" : "Deactivated").DynamicInvoke(listener);
            }
        }

        sealed class WorldState
        {
            public IntPtr At;
            public Vector3 Gravity;
            public readonly List<Body> Bodies = new List<Body>();
            public readonly HashSet<IntPtr> BodySet = new HashSet<IntPtr>();
            public readonly List<AabbPhantom> AabbPhantoms = new List<AabbPhantom>();
            public SimulationState Simulation;
            public BreakOffExtension BreakOff;
            public readonly List<ConstraintRecord> Constraints = new List<ConstraintRecord>();
        }

        static readonly ConcurrentDictionary<IntPtr, Body> Bodies = new ConcurrentDictionary<IntPtr, Body>();

        static readonly ConcurrentDictionary<IntPtr, WorldState> Worlds = new ConcurrentDictionary<IntPtr, WorldState>();

        static WorldState WorldOf(IntPtr at)
        {
            return Worlds.GetOrAdd(at, handle => new WorldState { At = handle });
        }

        static Body Of(IntPtr at) { return Bodies[at]; }

        // ---- layout

        public static void HkEntity_GetFieldOffsets(out int userData, out int transform, out int rotation, out int linear, out int angular, out int motionType, out int island, out int world)
        {
            userData = UserData; transform = Transform; rotation = Rotation; linear = Linear; angular = Angular; motionType = MotionType; island = Island; world = InWorld;
        }

        public static void HkSimulationIsland_GetOffsets(out int active, out int bit) { active = 0; bit = 0; }

        // ---- bodies

        public static IntPtr HkRigidBody_Create(IntPtr info)
        {
            var body = new Body
            {
                At = Memory.New(),
                Island = Memory.New(),
                Shape = Memory.Get<IntPtr>(info, "Shape"),
                Mass = Memory.Get<float>(info, "Mass"),
                CenterOfMass = Memory.Get<Vector3>(info, "CenterOfMass"),
                LinearDamping = Memory.Get<float>(info, "LinearDamping"),
                AngularDamping = Memory.Get<float>(info, "AngularDamping"),
            };
            Matrix inertia = Memory.Get<Matrix>(info, "Inertia");
            if (inertia != default(Matrix))
                body.Inertia = inertia;
            float friction = Memory.Get<float>(info, "Friction");
            if (friction > 0)
                body.Friction = friction;
            float restitution = Memory.Get<float>(info, "Restitution");
            if (restitution > 0)
                body.Restitution = restitution;
            float maxLinear = Memory.Get<float>(info, "MaxLinearVelocity");
            if (maxLinear > 0)
                body.MaxLinear = maxLinear;
            float maxAngular = Memory.Get<float>(info, "MaxAngularVelocity");
            if (maxAngular > 0)
                body.MaxAngular = maxAngular;
            int filterInfo = Memory.Get<int>(info, "CollisionFilterInfo");
            if (filterInfo != 0)
                body.Filter = (uint)filterInfo;
            *(IntPtr*)(body.At + Island) = body.Island;
            int motion = Memory.Get<int>(info, "MotionType");
            body.Kind = motion == 0 ? Motion.Dynamic : (Motion)motion;
            body.Turn = Memory.Get<Quaternion>(info, "Rotation");
            if (body.Turn == default(Quaternion))
                body.Turn = Quaternion.Identity;
            Matrix at = Matrix.CreateFromQuaternion(body.Turn);
            at.Translation = Memory.Get<Vector3>(info, "Position");
            body.Place(at);
            body.Velocity = Memory.Get<Vector3>(info, "LinearVelocity");
            body.Spin = Memory.Get<Vector3>(info, "AngularVelocity");
            Bodies[body.At] = body;
            return body.At;
        }

        public static IntPtr HkRigidBody_CreateWithCustomVelocity(IntPtr info) { return HkRigidBody_Create(info); }

        public static IntPtr HkRigidBody_FromShape(IntPtr shape)
        {
            IntPtr info = Memory.New();
            Memory.Set(info, "Shape", shape);
            return HkRigidBody_Create(info);
        }

        public static IntPtr HkRigidBody_Clone(IntPtr other)
        {
            Body from = Of(other);
            Body body = Of(HkRigidBody_FromShape(from.Shape));
            body.Kind = from.Kind;
            body.Matrix = from.Matrix;
            body.Mass = from.Mass;
            body.CenterOfMass = from.CenterOfMass;
            return body.At;
        }

        public static void HkRigidBodyCinfo_SetMassProperties(IntPtr info, IntPtr properties)
        {
            Memory.Set(info, "Mass", ((float*)properties)[1]);
            Memory.Set(info, "CenterOfMass", *(Vector3*)(properties + 8));
            Memory.Set(info, "Inertia", *(Matrix*)(properties + 20));
        }

        public static void HkRigidBodyCinfo_ComputeShapeMass(IntPtr info, IntPtr shape, float mass) { Memory.Set(info, "Mass", mass); }
        public static void HkRigidBodyCinfo_CalculateBoxInertiaTensor(IntPtr info, Vector3 half, float mass) { Memory.Set(info, "Mass", mass); }
        public static void HkRigidBodyCinfo_CalculateSphereInertiaTensor(IntPtr info, float radius, float mass) { Memory.Set(info, "Mass", mass); }

        public static void HkRigidBody_SetMassProperties(IntPtr at, IntPtr properties)
        {
            Body body = Of(at);
            body.Mass = ((float*)properties)[1];
            body.CenterOfMass = *(Vector3*)(properties + 8);
            body.Inertia = *(Matrix*)(properties + 20);
        }

        public static float HkRigidBody_GetMass(IntPtr at) { return Of(at).Mass; }
        public static void HkRigidBody_SetMass(IntPtr at, float mass) { Of(at).Mass = mass; }
        public static Vector3 HkRigidBody_GetCenterOfMassLocal(IntPtr at) { return Of(at).CenterOfMass; }
        public static void HkRigidBody_SetCenterOfMassLocal(IntPtr at, Vector3 value) { Of(at).CenterOfMass = value; }
        public static Vector3 HkRigidBody_GetCenterOfMassWorld(IntPtr at) { return Center(Of(at)); }
        public static Matrix HkRigidBody_GetInertiaTensor(IntPtr at) { return Of(at).Inertia; }
        public static void HkRigidBody_SetInertiaTensor(IntPtr at, Matrix value) { Of(at).Inertia = value; }
        public static Matrix HkRigidBody_GetInverseInertiaTensor(IntPtr at) { return Inverse(Of(at).Inertia); }
        public static void HkRigidBody_SetInverseInertiaTensor(IntPtr at, Matrix value) { Of(at).Inertia = Inverse(value); }

        static Matrix Inverse(Matrix m) { return Math.Abs(m.Determinant()) < 1e-12f ? Matrix.Identity : Matrix.Invert(m); }
        static Vector3 Center(Body body) { return Vector3.Transform(body.CenterOfMass, body.Matrix); }

        public static int HkRigidBody_GetMotionType(IntPtr at) { return (int)Of(at).Kind; }

        public static void HkRigidBody_UpdateMotionType(IntPtr at, int kind)
        {
            Body body = Of(at);
            body.Kind = (Motion)kind;
            if (body.Kind == Motion.Fixed)
                body.Velocity = body.Spin = Vector3.Zero;
            body.Activate(body.Kind != Motion.Fixed);
        }

        public static IntPtr HkRigidBody_GetShape(IntPtr at) { return Of(at).Shape; }
        public static int HkRigidBody_SetShape(IntPtr at, IntPtr shape) { Of(at).Shape = shape; return 0; }

        public static Quaternion HkRigidBody_GetRotation(IntPtr at) { return Of(at).Turn; }
        public static Vector3 HkRigidBody_GetPosition(IntPtr at) { return Of(at).Position; }
        public static void HkRigidBody_SetPosition(IntPtr at, Vector3 value) { Of(at).Position = value; }

        public static void HkRigidBody_SetRotation(IntPtr at, Quaternion value)
        {
            Body body = Of(at);
            Matrix m = Matrix.CreateFromQuaternion(value);
            m.Translation = body.Position;
            body.Turn = value;
            body.Place(m);
        }

        public static void HkRigidBody_SetWorldMatrix(IntPtr at, Matrix value) { Of(at).Matrix = value; }
        public static void HkRigidBody_SetTransform(IntPtr at, Matrix value) { Of(at).Matrix = value; }

        public static Matrix HkRigidBody_PredictRigidBodyMatrix(IntPtr at, float time, IntPtr world)
        {
            Body body = Of(at);
            Matrix m = body.Matrix;
            m.Translation += body.Velocity * time;
            return m;
        }

        public static Vector3 HkRigidBody_GetLinearVelocity(IntPtr at) { return Of(at).Velocity; }
        public static Vector3 HkRigidBody_GetAngularVelocity(IntPtr at) { return Of(at).Spin; }
        public static void HkRigidBody_SetLinearVelocity(IntPtr at, Vector3 value) { Push(Of(at), value, Of(at).Spin); }
        public static void HkRigidBody_SetAngularVelocity(IntPtr at, Vector3 value) { Push(Of(at), Of(at).Velocity, value); }

        static void Push(Body body, Vector3 linear, Vector3 angular)
        {
            if (body.Kind == Motion.Fixed)
                return;
            bool wakes = linear != body.Velocity || angular != body.Spin;
            body.Velocity = linear;
            body.Spin = angular;
            if (wakes)
                body.Activate(true);
        }

        public static float HkRigidBody_GetLinearDamping(IntPtr at) { return Of(at).LinearDamping; }
        public static void HkRigidBody_SetLinearDamping(IntPtr at, float value) { Of(at).LinearDamping = value; }
        public static float HkRigidBody_GetAngularDamping(IntPtr at) { return Of(at).AngularDamping; }
        public static void HkRigidBody_SetAngularDamping(IntPtr at, float value) { Of(at).AngularDamping = value; }
        public static float HkRigidBody_GetMaxLinearVelocity(IntPtr at) { return Of(at).MaxLinear; }
        public static void HkRigidBody_SetMaxLinearVelocity(IntPtr at, float value) { Of(at).MaxLinear = value; }
        public static float HkRigidBody_GetMaxAngularVelocity(IntPtr at) { return Of(at).MaxAngular; }
        public static void HkRigidBody_SetMaxAngularVelocity(IntPtr at, float value) { Of(at).MaxAngular = value; }
        public static uint HkRigidBody_GetCollisionFilterInfo(IntPtr at) { return Of(at).Filter; }
        public static void HkRigidBody_SetCollisionFilterInfo(IntPtr at, uint value) { Of(at).Filter = value; }
        public static int HkRigidBody_GetLayer(IntPtr at) { return (int)(Of(at).Filter & 31u); }
        public static void HkRigidBody_SetLayer(IntPtr at, int value) { Of(at).Filter = (Of(at).Filter & ~31u) | ((uint)value & 31u); }
        public static float HkRigidBody_GetFriction(IntPtr at) { return Of(at).Friction; }
        public static void HkRigidBody_SetFriction(IntPtr at, float value) { Of(at).Friction = value; }
        public static float HkRigidBody_GetRestitution(IntPtr at) { return Of(at).Restitution; }
        public static void HkRigidBody_SetRestitution(IntPtr at, float value) { Of(at).Restitution = value; }

        public static void HkRigidBody_Activate(IntPtr at) { Of(at).Activate(true); }
        public static void HkRigidBody_ActivateAsCriticalOperation(IntPtr at) { Of(at).Activate(true); }
        public static void HkRigidBody_Deactivate(IntPtr at) { Of(at).Activate(false); }
        public static void HkRigidBody_RequestDeactivation(IntPtr at) { Of(at).Activate(false); }

        // ---- forces

        public static void HkRigidBody_ApplyLinearImpulse(IntPtr at, Vector3 impulse)
        {
            Body body = Of(at);
            if (body.Moves && body.Mass > 0)
                Push(body, body.Velocity + impulse / body.Mass, body.Spin);
        }

        public static void HkRigidBody_ApplyAngularImpulse(IntPtr at, Vector3 impulse)
        {
            Body body = Of(at);
            if (!body.Moves)
                return;
            Matrix turn = Matrix.CreateFromQuaternion(body.Turn);
            Vector3 local = Vector3.TransformNormal(impulse, Matrix.Transpose(turn));
            Push(body, body.Velocity, body.Spin + Vector3.TransformNormal(Vector3.TransformNormal(local, Inverse(body.Inertia)), turn));
        }

        public static void HkRigidBody_ApplyPointImpulse(IntPtr at, Vector3 impulse, Vector3 point)
        {
            HkRigidBody_ApplyLinearImpulse(at, impulse);
            HkRigidBody_ApplyAngularImpulse(at, Vector3.Cross(point - Center(Of(at)), impulse));
        }

        public static void HkRigidBody_ApplyForce(IntPtr at, float time, Vector3 force) { HkRigidBody_ApplyLinearImpulse(at, force * time); }
        public static void HkRigidBody_ApplyForceToPoint(IntPtr at, float time, Vector3 force, Vector3 point) { HkRigidBody_ApplyPointImpulse(at, force * time, point); }
        public static void HkRigidBody_ApplyTorque(IntPtr at, float time, Vector3 torque) { HkRigidBody_ApplyAngularImpulse(at, torque * time); }

        public static IntPtr HkRigidBody_GetGravityAction(IntPtr at, IntPtr action, Vector3 gravity)
        {
            if (action == IntPtr.Zero)
                action = Memory.New();
            Memory.Set(action, "Body", at);
            Memory.Set(action, "Gravity", gravity);
            return action;
        }

        public static void HkRigidBody_AddGravityAction(IntPtr at, IntPtr action) { Of(at).GravityAction = action; }
        public static bool HkRigidBody_HasGravity(IntPtr at) { return Of(at).GravityAction != IntPtr.Zero; }
        public static void HkRigidBody_SetGravity(IntPtr action, Vector3 gravity) { Memory.Set(action, "Gravity", gravity); }
        public static Vector3 HkRigidBody_GetGravity(IntPtr action) { return Memory.Get<Vector3>(action, "Gravity"); }

        public static void HkRigidBody_ReleaseGravity(IntPtr action)
        {
            Body body;
            if (Bodies.TryGetValue(Memory.Get<IntPtr>(action, "Body"), out body) && body.GravityAction == action)
                body.GravityAction = IntPtr.Zero;
        }

        // ---- characters: the character and its body are one

        public static IntPtr HkCharacterRigidBody_Create(IntPtr info, float maxSpeed)
        {
            IntPtr at = HkRigidBody_Create(info);
            Body body = Of(at);
            body.Kind = Motion.Character;
            float maxSlope = Memory.Get<float>(info, "MaxSlope");
            if (maxSlope > 0f)
                body.CharacterMaxSlope = maxSlope;
            float supportDist = Memory.Get<float>(info, "SupportDistance");
            if (supportDist > 0f)
                body.CharacterSupportDistance = supportDist;
            return at;
        }

        public static IntPtr HkCharacterRigidBody_GetCharacterRigidbody(IntPtr at) { return at; }
        public static Vector3 HkCharacterRigidBody_GetPosition(IntPtr at) { return Of(at).Position; }
        public static void HkCharacterRigidBody_SetPosition(IntPtr at, Vector3 value) { Of(at).Position = value; }
        public static Vector3 HkCharacterRigidBody_GetLinearVelocity(IntPtr at) { return Of(at).Velocity; }
        public static void HkCharacterRigidBody_SetLinearVelocity(IntPtr at, Vector3 value) { HkRigidBody_SetLinearVelocity(at, value); }
        public static Vector3 HkCharacterRigidBody_GetAngularVelocity(IntPtr at) { return Of(at).Spin; }
        public static void HkCharacterRigidBody_SetAngularVelocity(IntPtr at, Vector3 value) { HkRigidBody_SetAngularVelocity(at, value); }
        public static void HkCharacterRigidBody_ApplyLinearImpulse(IntPtr at, Vector3 impulse) { HkRigidBody_ApplyLinearImpulse(at, impulse); }
        public static void HkCharacterRigidBody_ApplyAngularImpulse(IntPtr at, Vector3 impulse) { HkRigidBody_ApplyAngularImpulse(at, impulse); }
        public static Matrix HkCharacterRigidBody_GetRigidBodyTransform(IntPtr at) { return Of(at).Matrix; }
        public static void HkCharacterRigidBody_SetRigidBodyTransform(IntPtr at, Matrix value) { Of(at).Matrix = value; }
        public static int HkCharacterRigidBody_GetState(IntPtr at) { return Of(at).CharacterState; }
        public static void HkCharacterRigidBody_SetState(IntPtr at, int value) { Of(at).CharacterState = value; }
        public static void HkCharacterRigidBody_SetDefaultShape(IntPtr at, IntPtr shape) { if (shape != IntPtr.Zero) Of(at).Shape = shape; }
        public static void HkCharacterRigidBody_SetShapeForCrouch(IntPtr at, IntPtr shape) { if (shape != IntPtr.Zero) Of(at).Shape = shape; }
        public static void HkCharacterRigidBody_SetSupportDistance(IntPtr at, float distance) { Of(at).CharacterSupportDistance = Math.Max(0.02f, distance); }
        public static void HkCharacterRigidBody_SetMaxSlope(IntPtr at, float value) { Of(at).CharacterMaxSlope = value; }
        public static float HkCharacterRigidBody_GetMaxSlope(IntPtr at) { return Of(at).CharacterMaxSlope; }
        public static bool HkCharacterRigidBody_IsSupported(IntPtr at) { return Of(at).CharacterSupported; }
        public static Vector3 HkCharacterRigidBody_GetSupportNormal(IntPtr at) { return Of(at).CharacterSupportNormal; }
        public static Vector3 HkCharacterRigidBody_GetGroundVelocity(IntPtr at) { return Of(at).CharacterGroundVelocity; }
        public static void HkCharacterRigidBody_SetPreviousSupportedState(IntPtr at, bool supported) { Of(at).CharacterSupported = supported; }
        public static void HkCharacterRigidBody_ResetSurfaceVelocity(IntPtr at) { Of(at).CharacterGroundVelocity = Vector3.Zero; }

        public static void HkCharacterRigidBody_SetWalkingState(IntPtr at, IntPtr shape, float jumpHeight, float gainSpeed, float maxCharacterSpeed)
        {
            Body body = Of(at);
            body.CharacterFlying = false;
            if (shape != IntPtr.Zero)
                body.Shape = shape;
        }

        public static void HkCharacterRigidBody_SetFlyingState(IntPtr at, IntPtr shape, float maxCharacterSpeed, float maxAcceleration)
        {
            Body body = Of(at);
            body.CharacterFlying = true;
            body.CharacterState = 4;
            if (shape != IntPtr.Zero)
                body.Shape = shape;
        }

        public static void HkCharacterRigidBody_UpdateSupport(IntPtr at, float timeInSec)
        {
            Body body = Of(at);
            UpdateCharacterSupport(body, body.Matrix.Up);
        }

        public static void HkCharacterRigidBody_StepSimulation(IntPtr at, float timeInSec, bool jump, bool wantJump, bool atLadder, float posX, float posY, float speed, float elevate, Vector3 up, Vector3 forward, Vector3 elevateVector, Vector3 elevateUpVector, Vector3 gravity, float jumpHeight, out Vector3 angularVelocity)
        {
            angularVelocity = Vector3.Zero;
            Body body = Of(at);
            Vector3 upDir = up.LengthSquared() > 1e-6f ? Vector3.Normalize(up) : Vector3.Up;
            UpdateCharacterSupport(body, upDir);
            if (body.CharacterFlying)
                return;

            Vector3 fwdDir = forward - upDir * Vector3.Dot(forward, upDir);
            fwdDir = fwdDir.LengthSquared() > 1e-6f ? Vector3.Normalize(fwdDir) : Vector3.Forward;
            Vector3 rightDir = Vector3.Cross(fwdDir, upDir);

            Vector3 groundVel = body.CharacterGroundVelocity;
            Vector3 desiredHoriz = (fwdDir * posY + rightDir * posX) * speed + (groundVel - upDir * Vector3.Dot(groundVel, upDir));
            float vUp = Vector3.Dot(body.Velocity, upDir);

            if (body.CharacterSupported)
            {
                if (jump && jumpHeight > 0f)
                {
                    float g = Math.Max(gravity.Length(), 1f);
                    vUp = (float)Math.Sqrt(2f * g * jumpHeight);
                    body.CharacterSupported = false;
                    body.CharacterState = 3;
                }
                else
                {
                    vUp = Math.Max(vUp, Vector3.Dot(groundVel, upDir));
                }
                Push(body, desiredHoriz + upDir * vUp, Vector3.Zero);
            }
            else if (timeInSec > 0f)
            {
                Push(body, body.Velocity + gravity * timeInSec, Vector3.Zero);
            }
        }

        static void UpdateCharacterSupport(Body body, Vector3 up)
        {
            if (body.World == IntPtr.Zero)
            {
                body.CharacterSupported = false;
                body.CharacterGroundVelocity = Vector3.Zero;
                return;
            }
            Vector3 upDir = up.LengthSquared() > 1e-6f ? Vector3.Normalize(up) : Vector3.Up;
            float bottomExtent = 0.9f;
            Shape shape;
            if (Shapes.TryGetValue(body.Shape, out shape))
            {
                float minY = shape.GetLocalBounds().Min.Y;
                if (minY < -0.1f)
                    bottomExtent = -minY;
            }
            Vector3 from = body.Position;
            Vector3 to = from - upDir * (bottomExtent + body.CharacterSupportDistance + 0.15f);
            HitInfoRecord hit;
            float unused;
            if (CastRayClosest(body.World, from, to, body.Filter, true, out unused, &hit, body))
            {
                float cosSlope = (float)Math.Cos(Math.Clamp(body.CharacterMaxSlope, 0.1f, 1.55f));
                if (Vector3.Dot(hit.Normal, upDir) >= cosSlope)
                {
                    body.CharacterSupported = true;
                    body.CharacterSupportNormal = hit.Normal;
                    Body support;
                    body.CharacterGroundVelocity = Bodies.TryGetValue(hit.Body, out support) ? support.Velocity : Vector3.Zero;
                    if (!body.CharacterFlying)
                        body.CharacterState = 0;
                    return;
                }
            }
            body.CharacterSupported = false;
            body.CharacterSupportNormal = upDir;
            body.CharacterGroundVelocity = Vector3.Zero;
            if (!body.CharacterFlying)
                body.CharacterState = 1;
        }

        // ---- listeners

        public static IntPtr HkActivationListener_Create(Delegate activated, Delegate deactivated)
        {
            IntPtr listener = Memory.New();
            Memory.Set(listener, "Activated", activated);
            Memory.Set(listener, "Deactivated", deactivated);
            return listener;
        }

        public static void HkEntity_AddActivationListener(IntPtr at, IntPtr listener) { Of(at).Listeners.Add(listener); }
        public static void HkEntity_RemoveActivationListener(IntPtr at, IntPtr listener) { Of(at).Listeners.Remove(listener); }

        // ---- the world

        public static IntPtr HkWorld_Create(bool enableGlobalGravity, float broadphaseCubeSideLength, float contactRestingVelocity, bool enableMultithreading, int solverIterations, Delegate broadPhaseCallback)
        {
            IntPtr handle = Memory.New();
            var state = WorldOf(handle);
            state.Gravity = enableGlobalGravity ? new Vector3(0, -9.8f, 0) : Vector3.Zero;
            return handle;
        }

        public static IntPtr HkWorld_CreateCInfo(IntPtr cInfo, Delegate broadPhaseCallback)
        {
            IntPtr handle = Memory.New();
            var state = WorldOf(handle);
            if (cInfo != IntPtr.Zero)
                state.Gravity = *(Vector3*)cInfo;
            return handle;
        }

        public static Vector3 HkWorld_GetGravity(IntPtr world)
        {
            WorldState state;
            return Worlds.TryGetValue(world, out state) ? state.Gravity : Vector3.Zero;
        }

        public static void HkWorld_SetGravity(IntPtr world, Vector3 value)
        {
            WorldOf(world).Gravity = value;
        }

        public static void HkWorld_Release(IntPtr world, IntPtr filter, IntPtr penetrationHits, IntPtr addBatch, IntPtr removeBatch)
        {
            WorldState state;
            if (Worlds.TryRemove(world, out state))
            {
                foreach (Body body in state.Bodies.ToArray())
                    ClearPhantomOverlaps(state, body);
                DisposeSimulation(state);
                state.Bodies.Clear();
                state.BodySet.Clear();
                state.Constraints.Clear();
                state.AabbPhantoms.Clear();
            }
            WorldFilters.TryRemove(world, out _);
            Filters.TryRemove(filter, out _);
        }

        public static void HkWorld_AddEntity(IntPtr world, IntPtr at)
        {
            Body body = Of(at);
            WorldState state = WorldOf(world);
            body.World = *(IntPtr*)(at + InWorld) = world;
            if (state.BodySet.Add(at))
                state.Bodies.Add(body);
            body.Activate(true);
        }

        public static void HkWorld_RemoveEntity(IntPtr world, IntPtr at)
        {
            Body body = Of(at);
            IntPtr currentWorld = body.World;
            if (currentWorld != IntPtr.Zero)
            {
                WorldState state;
                if (Worlds.TryGetValue(currentWorld, out state))
                {
                    ClearPhantomOverlaps(state, body);
                    RemoveFromSimulation(state, body);
                    if (state.BodySet.Remove(at))
                        state.Bodies.Remove(body);
                }
            }
            body.Activate(false);
            body.World = *(IntPtr*)(at + InWorld) = IntPtr.Zero;
        }

        public static void HkRigidBody_RemoveFromWorld(IntPtr at) { HkWorld_RemoveEntity(IntPtr.Zero, at); }

        static readonly ConcurrentDictionary<IntPtr, List<IntPtr>> Batches = new ConcurrentDictionary<IntPtr, List<IntPtr>>();

        public static IntPtr HkWorld_EnsureBatchSizes(IntPtr batch, out int size, int count, int wanted)
        {
            if (batch == IntPtr.Zero)
                Batches[batch = Memory.New()] = new List<IntPtr>();
            size = Math.Max(128, wanted * 2);
            return batch;
        }

        public static void HkWorld_SetBatchBody(IntPtr batch, int index, IntPtr body)
        {
            List<IntPtr> bodies = Batches[batch];
            while (bodies.Count <= index)
                bodies.Add(IntPtr.Zero);
            bodies[index] = body;
        }

        public static void HkWorld_AddEntityBatch(IntPtr world, IntPtr batch, int count)
        {
            foreach (IntPtr at in Batches[batch].Take(count).ToArray())
                HkWorld_AddEntity(world, at);
        }

        public static void HkWorld_RemoveEntityBatch(IntPtr world, IntPtr batch, int count)
        {
            foreach (IntPtr at in Batches[batch].Take(count).ToArray())
                HkWorld_RemoveEntity(world, at);
        }

        public static IntPtr HkWorld_GetFixedBody(IntPtr world)
        {
            IntPtr body = Memory.Get<IntPtr>(world, "FixedBody");
            if (body == IntPtr.Zero)
            {
                Memory.Set(world, "FixedBody", body = HkRigidBody_FromShape(IntPtr.Zero));
                HkRigidBody_UpdateMotionType(body, (int)Motion.Fixed);
            }
            return body;
        }

        public static void HkWorld_StepDeltaTime(IntPtr world, float time)
        {
            WorldState state;
            if (!Worlds.TryGetValue(world, out state))
                return;
            StepSimulation(state, time);
            UpdatePhantoms(state);
        }

        public static void HkWorld_StepMultiThreaded(IntPtr world, IntPtr queue, IntPtr pool, float time) { HkWorld_StepDeltaTime(world, time); }

        static void Step(Body body, float time)
        {
            if (body.Moves)
            {
                if (body.GravityAction != IntPtr.Zero)
                    body.Velocity += HkRigidBody_GetGravity(body.GravityAction) * time;
                body.Velocity *= Math.Max(0, 1 - body.LinearDamping * time);
                body.Spin *= Math.Max(0, 1 - body.AngularDamping * time);
                body.Velocity = Vector3.ClampToSphere(body.Velocity, body.MaxLinear);
                body.Spin = Vector3.ClampToSphere(body.Spin, body.MaxAngular);
            }
            Vector3 center = Center(body) + body.Velocity * time;
            float angle = body.Spin.Length() * time;
            Matrix m = body.Matrix;
            if (angle > 1e-7f)
            {
                body.Turn = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.Normalize(body.Spin), angle) * body.Turn);
                m = Matrix.CreateFromQuaternion(body.Turn);
            }
            m.Translation = Vector3.Zero;
            m.Translation = center - Vector3.Transform(body.CenterOfMass, m);
            body.Place(m);
        }
    }
}
