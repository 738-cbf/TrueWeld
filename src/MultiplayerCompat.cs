using System;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    /// <summary>
    /// Reflection-only compatibility layer for LunaMultiplayer (LMP 0.29.x, LmpClient.dll).
    /// Zero hard third-party assembly references: degrades cleanly to no-op when LMP is absent.
    ///
    /// Notes on ProtoVessel compatibility:
    ///   Part.DemoteToPhysicslessPart() mutates only Part.physicalSignificance and
    ///   Part.previousPhysicalSignificance (runtime enums), never Part.PhysicsSignificance
    ///   (config int). ProtoPartSnapshot serializes none of those fields, so LMP
    ///   ProtoVessel payloads stay 100% stock-compatible.
    /// </summary>
    internal static class MultiplayerCompat
    {
        private const int ClientStateConnected = 2;
        private const int ClientStateRunning = 36;
        private const int LockTypeUpdate = 5;
        private const int LockTypeControl = 6;

        private static bool initialized;
        private static bool isLoaded;
        private static bool eventsSubscribed;

        // Cached reflection handles (all resolved once against LmpClient.dll)
        private static PropertyInfo networkStateProp;
        private static PropertyInfo currentSettingsProp;
        private static PropertyInfo playerNameProp;
        private static PropertyInfo lockQueryProp;
        private static MethodInfo controlLockExistsMethod;
        private static MethodInfo controlLockBelongsMethod;
        private static MethodInfo getControlLockOwnerMethod;
        private static MethodInfo updateLockExistsMethod;
        private static MethodInfo updateLockBelongsMethod;
        private static MethodInfo getUpdateLockOwnerMethod;
        private static PropertyInfo isSpectatingProp;
        private static PropertyInfo safetyBubbleSingletonProp;
        private static MethodInfo isInSafetyBubbleMethod;
        private static PropertyInfo vesselRemoveSingletonProp;
        private static MethodInfo vesselWillBeKilledMethod;
        private static PropertyInfo warpSingletonProp;
        private static PropertyInfo currentlyWarpingProp;
        private static PropertyInfo currentSubspaceProp;
        private static PropertyInfo vesselProtoSingletonProp;
        private static PropertyInfo vesselProtosProp;
        private static PropertyInfo protoQueueIsEmptyProp;
        private static PropertyInfo vesselPositionSingletonProp;
        private static MethodInfo vesselHavePosUpdatesMethod;

        // Lock event subscription state
        private static object onLockAcquireEvent;
        private static object onLockReleaseEvent;
        private static MethodInfo onLockAcquireAdd;
        private static MethodInfo onLockAcquireRemove;
        private static MethodInfo onLockReleaseAdd;
        private static MethodInfo onLockReleaseRemove;
        private static Delegate onLockAcquireDelegate;
        private static Delegate onLockReleaseDelegate;
        private static PropertyInfo lockDefTypeProp;
        private static PropertyInfo lockDefVesselIdProp;
        private static PropertyInfo lockDefPlayerNameProp;
        private static Action<Guid> localLockAcquiredCallback;
        private static Action<Guid> localLockReleasedCallback;

        internal static bool IsLoaded
        {
            get
            {
                EnsureInitialized();
                return isLoaded;
            }
        }

        internal static bool IsConnected
        {
            get
            {
                EnsureInitialized();
                if (!isLoaded || networkStateProp == null)
                {
                    return false;
                }

                try
                {
                    object state = networkStateProp.GetValue(null, null);
                    return state != null && Convert.ToInt32(state) >= ClientStateConnected;
                }
                catch
                {
                    return false;
                }
            }
        }

        internal static bool IsRunning
        {
            get
            {
                EnsureInitialized();
                if (!isLoaded || networkStateProp == null)
                {
                    return false;
                }

                try
                {
                    object state = networkStateProp.GetValue(null, null);
                    return state != null && Convert.ToInt32(state) >= ClientStateRunning;
                }
                catch
                {
                    return false;
                }
            }
        }

        internal static bool IsSpectating
        {
            get
            {
                if (!IsConnected || isSpectatingProp == null)
                {
                    return false;
                }

                try
                {
                    return (bool)isSpectatingProp.GetValue(null, null);
                }
                catch
                {
                    return false;
                }
            }
        }

        internal static bool IsWarping
        {
            get
            {
                if (!IsConnected || warpSingletonProp == null || currentlyWarpingProp == null)
                {
                    return false;
                }

                try
                {
                    object singleton = warpSingletonProp.GetValue(null, null);
                    return singleton != null && (bool)currentlyWarpingProp.GetValue(singleton, null);
                }
                catch
                {
                    return false;
                }
            }
        }

        internal static int CurrentSubspace
        {
            get
            {
                if (!IsConnected || warpSingletonProp == null || currentSubspaceProp == null)
                {
                    return -1;
                }

                try
                {
                    object singleton = warpSingletonProp.GetValue(null, null);
                    return singleton != null ? (int)currentSubspaceProp.GetValue(singleton, null) : -1;
                }
                catch
                {
                    return -1;
                }
            }
        }

        internal static string LocalPlayerName
        {
            get
            {
                EnsureInitialized();
                if (!isLoaded || currentSettingsProp == null || playerNameProp == null)
                {
                    return null;
                }

                try
                {
                    object settings = currentSettingsProp.GetValue(null, null);
                    return settings != null ? playerNameProp.GetValue(settings, null) as string : null;
                }
                catch
                {
                    return null;
                }
            }
        }

        internal static bool IsInSafetyBubble(Vessel vessel)
        {
            if (vessel == null || !IsConnected ||
                safetyBubbleSingletonProp == null || isInSafetyBubbleMethod == null)
            {
                return false;
            }

            try
            {
                object singleton = safetyBubbleSingletonProp.GetValue(null, null);
                if (singleton == null)
                {
                    return false;
                }

                return (bool)isInSafetyBubbleMethod.Invoke(singleton, new object[] { vessel });
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsVesselBeingRemoved(Vessel vessel)
        {
            if (vessel == null || !IsConnected ||
                vesselRemoveSingletonProp == null || vesselWillBeKilledMethod == null)
            {
                return false;
            }

            try
            {
                object singleton = vesselRemoveSingletonProp.GetValue(null, null);
                if (singleton == null)
                {
                    return false;
                }

                return (bool)vesselWillBeKilledMethod.Invoke(singleton, new object[] { vessel.id });
            }
            catch
            {
                return false;
            }
        }

        internal static bool HasPendingProtoReload(Vessel vessel)
        {
            if (vessel == null || !IsConnected ||
                vesselProtoSingletonProp == null || vesselProtosProp == null)
            {
                return false;
            }

            try
            {
                object singleton = vesselProtoSingletonProp.GetValue(null, null);
                if (singleton == null)
                {
                    return false;
                }

                IDictionary protos = vesselProtosProp.GetValue(singleton, null) as IDictionary;
                if (protos == null || !protos.Contains(vessel.id))
                {
                    return false;
                }

                object queue = protos[vessel.id];
                if (queue == null)
                {
                    return false;
                }

                if (protoQueueIsEmptyProp == null)
                {
                    protoQueueIsEmptyProp = queue.GetType().GetProperty("IsEmpty", BindingFlags.Public | BindingFlags.Instance);
                }

                if (protoQueueIsEmptyProp != null)
                {
                    return !(bool)protoQueueIsEmptyProp.GetValue(queue, null);
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        internal static bool HasPendingPositionUpdates(Vessel vessel)
        {
            if (vessel == null || !IsConnected ||
                vesselPositionSingletonProp == null || vesselHavePosUpdatesMethod == null)
            {
                return false;
            }

            try
            {
                object singleton = vesselPositionSingletonProp.GetValue(null, null);
                if (singleton == null)
                {
                    return false;
                }

                return (bool)vesselHavePosUpdatesMethod.Invoke(singleton, new object[] { vessel.id });
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsVesselRemote(Vessel vessel)
        {
            string reason;
            return IsVesselRemote(vessel, out reason);
        }

        internal static bool IsVesselRemote(Vessel vessel, out string reason)
        {
            reason = null;
            if (vessel == null || !IsConnected)
            {
                return false;
            }

            try
            {
                if (IsSpectating)
                {
                    reason = "LMP spectating";
                    return true;
                }

                if (lockQueryProp == null)
                {
                    return false;
                }

                object lockQuery = lockQueryProp.GetValue(null, null);
                if (lockQuery == null)
                {
                    return false;
                }

                string localPlayer = LocalPlayerName ?? String.Empty;
                object[] idArgs = { vessel.id };
                object[] idAndPlayerArgs = { vessel.id, localPlayer };

                if (controlLockExistsMethod != null && controlLockBelongsMethod != null)
                {
                    bool exists = (bool)controlLockExistsMethod.Invoke(lockQuery, idArgs);
                    if (exists && !(bool)controlLockBelongsMethod.Invoke(lockQuery, idAndPlayerArgs))
                    {
                        string owner = getControlLockOwnerMethod != null
                            ? getControlLockOwnerMethod.Invoke(lockQuery, idArgs) as string
                            : null;
                        reason = "LMP control lock held by " + (String.IsNullOrEmpty(owner) ? "another player" : owner);
                        return true;
                    }
                }

                if (updateLockExistsMethod != null && updateLockBelongsMethod != null)
                {
                    bool exists = (bool)updateLockExistsMethod.Invoke(lockQuery, idArgs);
                    if (exists && !(bool)updateLockBelongsMethod.Invoke(lockQuery, idAndPlayerArgs))
                    {
                        string owner = getUpdateLockOwnerMethod != null
                            ? getUpdateLockOwnerMethod.Invoke(lockQuery, idArgs) as string
                            : null;
                        reason = "LMP update lock held by " + (String.IsNullOrEmpty(owner) ? "another player" : owner);
                        return true;
                    }
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        internal static string GetLockSummary(Guid vesselId)
        {
            if (!IsConnected || lockQueryProp == null)
            {
                return "disconnected";
            }

            try
            {
                object lockQuery = lockQueryProp.GetValue(null, null);
                if (lockQuery == null)
                {
                    return "unavailable";
                }

                object[] idArgs = { vesselId };
                string ctrl = getControlLockOwnerMethod != null
                    ? (getControlLockOwnerMethod.Invoke(lockQuery, idArgs) as string ?? "none")
                    : "?";
                string upd = getUpdateLockOwnerMethod != null
                    ? (getUpdateLockOwnerMethod.Invoke(lockQuery, idArgs) as string ?? "none")
                    : "?";
                return "control=" + ctrl + ",update=" + upd;
            }
            catch
            {
                return "error";
            }
        }

        internal static bool ShouldSkipWeld(Vessel vessel, out string reason)
        {
            reason = null;
            if (vessel == null || !IsConnected)
            {
                return false;
            }

            if (IsVesselBeingRemoved(vessel))
            {
                reason = "LMP vessel removal pending";
                return true;
            }

            if (IsVesselRemote(vessel, out reason))
            {
                return true;
            }

            if (IsWarping)
            {
                reason = "LMP warp in progress";
                return true;
            }

            if (IsInSafetyBubble(vessel) && !ReferenceEquals(vessel, FlightGlobals.ActiveVessel))
            {
                reason = "LMP vessel inside safety bubble";
                return true;
            }

            if (HasPendingProtoReload(vessel))
            {
                reason = "LMP proto reload queued";
                return true;
            }

            return false;
        }

        internal static bool IsSafeToAutoWeld(Vessel vessel)
        {
            string reason;
            return !ShouldSkipWeld(vessel, out reason);
        }

        internal static void SubscribeEvents(Action<Guid> onLocalLockAcquired, Action<Guid> onLocalLockReleased)
        {
            EnsureInitialized();
            localLockAcquiredCallback = onLocalLockAcquired;
            localLockReleasedCallback = onLocalLockReleased;
            if (!isLoaded || eventsSubscribed)
            {
                return;
            }

            try
            {
                if (onLockAcquireEvent != null && onLockAcquireAdd != null && onLockAcquireDelegate != null)
                {
                    onLockAcquireAdd.Invoke(onLockAcquireEvent, new object[] { onLockAcquireDelegate });
                }

                if (onLockReleaseEvent != null && onLockReleaseAdd != null && onLockReleaseDelegate != null)
                {
                    onLockReleaseAdd.Invoke(onLockReleaseEvent, new object[] { onLockReleaseDelegate });
                }

                eventsSubscribed = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[RuntimeWeld][LMP] Failed to subscribe to LMP lock events: " + ex.Message);
                BackgroundLogger.Log("WARN", "LMP lock event subscribe failed: " + ex.Message);
            }
        }

        internal static void UnsubscribeEvents()
        {
            localLockAcquiredCallback = null;
            localLockReleasedCallback = null;
            if (!eventsSubscribed)
            {
                return;
            }

            try
            {
                if (onLockAcquireEvent != null && onLockAcquireRemove != null && onLockAcquireDelegate != null)
                {
                    onLockAcquireRemove.Invoke(onLockAcquireEvent, new object[] { onLockAcquireDelegate });
                }

                if (onLockReleaseEvent != null && onLockReleaseRemove != null && onLockReleaseDelegate != null)
                {
                    onLockReleaseRemove.Invoke(onLockReleaseEvent, new object[] { onLockReleaseDelegate });
                }
            }
            catch
            {
                // Ignore cleanup exceptions during scene teardown.
            }
            finally
            {
                eventsSubscribed = false;
            }
        }

        private static void HandleLockAcquired(object lockDef)
        {
            DispatchLockEvent(lockDef, isAcquire: true);
        }

        private static void HandleLockReleased(object lockDef)
        {
            DispatchLockEvent(lockDef, isAcquire: false);
        }

        private static void DispatchLockEvent(object lockDef, bool isAcquire)
        {
            if (lockDef == null || lockDefTypeProp == null ||
                lockDefVesselIdProp == null || lockDefPlayerNameProp == null)
            {
                return;
            }

            try
            {
                int lockType = Convert.ToInt32(lockDefTypeProp.GetValue(lockDef, null));
                if (lockType != LockTypeControl && lockType != LockTypeUpdate)
                {
                    return;
                }

                Guid vesselId = (Guid)lockDefVesselIdProp.GetValue(lockDef, null);
                if (vesselId == Guid.Empty)
                {
                    return;
                }

                string owner = lockDefPlayerNameProp.GetValue(lockDef, null) as string;
                string local = LocalPlayerName;
                if (isAcquire)
                {
                    if (!String.IsNullOrEmpty(local) && String.Equals(owner, local, StringComparison.Ordinal))
                    {
                        Action<Guid> cb = localLockAcquiredCallback;
                        if (cb != null)
                        {
                            cb(vesselId);
                        }
                    }
                    else
                    {
                        // Another player acquired control/update lock on this vessel.
                        Action<Guid> cb = localLockReleasedCallback;
                        if (cb != null)
                        {
                            cb(vesselId);
                        }
                    }
                }
                else
                {
                    Action<Guid> cb = localLockReleasedCallback;
                    if (cb != null)
                    {
                        cb(vesselId);
                    }
                }
            }
            catch
            {
                // Never throw out of another mod's event dispatch.
            }
        }

        private static void EnsureInitialized()
        {
            if (initialized)
            {
                return;
            }

            initialized = true;
            try
            {
                Assembly lmpAsm = FindAssembly("LmpClient");
                if (lmpAsm == null)
                {
                    isLoaded = false;
                    return;
                }

                Type mainSystemType = lmpAsm.GetType("LmpClient.MainSystem", false);
                if (mainSystemType == null)
                {
                    isLoaded = false;
                    return;
                }

                networkStateProp = mainSystemType.GetProperty("NetworkState", BindingFlags.Public | BindingFlags.Static);

                Type settingsSystemType = lmpAsm.GetType("LmpClient.Systems.SettingsSys.SettingsSystem", false);
                if (settingsSystemType != null)
                {
                    currentSettingsProp = settingsSystemType.GetProperty("CurrentSettings", BindingFlags.Public | BindingFlags.Static);
                    if (currentSettingsProp != null)
                    {
                        playerNameProp = currentSettingsProp.PropertyType.GetProperty("PlayerName", BindingFlags.Public | BindingFlags.Instance);
                    }
                }

                Type lockSystemType = lmpAsm.GetType("LmpClient.Systems.Lock.LockSystem", false);
                if (lockSystemType != null)
                {
                    lockQueryProp = lockSystemType.GetProperty("LockQuery", BindingFlags.Public | BindingFlags.Static);
                    if (lockQueryProp != null)
                    {
                        Type lqType = lockQueryProp.PropertyType;
                        controlLockExistsMethod = lqType.GetMethod("ControlLockExists", new[] { typeof(Guid) });
                        controlLockBelongsMethod = lqType.GetMethod("ControlLockBelongsToPlayer", new[] { typeof(Guid), typeof(string) });
                        getControlLockOwnerMethod = lqType.GetMethod("GetControlLockOwner", new[] { typeof(Guid) });
                        updateLockExistsMethod = lqType.GetMethod("UpdateLockExists", new[] { typeof(Guid) });
                        updateLockBelongsMethod = lqType.GetMethod("UpdateLockBelongsToPlayer", new[] { typeof(Guid), typeof(string) });
                        getUpdateLockOwnerMethod = lqType.GetMethod("GetUpdateLockOwner", new[] { typeof(Guid) });
                    }
                }

                Type vesselCommonType = lmpAsm.GetType("LmpClient.VesselUtilities.VesselCommon", false);
                if (vesselCommonType != null)
                {
                    isSpectatingProp = vesselCommonType.GetProperty("IsSpectating", BindingFlags.Public | BindingFlags.Static);
                }

                Type safetyBubbleType = lmpAsm.GetType("LmpClient.Systems.SafetyBubble.SafetyBubbleSystem", false);
                if (safetyBubbleType != null)
                {
                    safetyBubbleSingletonProp = FindSingletonProperty(safetyBubbleType);
                    isInSafetyBubbleMethod = safetyBubbleType.GetMethod("IsInSafetyBubble", new[] { typeof(Vessel) });
                }

                Type vesselRemoveType = lmpAsm.GetType("LmpClient.Systems.VesselRemoveSys.VesselRemoveSystem", false);
                if (vesselRemoveType != null)
                {
                    vesselRemoveSingletonProp = FindSingletonProperty(vesselRemoveType);
                    vesselWillBeKilledMethod = vesselRemoveType.GetMethod("VesselWillBeKilled", new[] { typeof(Guid) });
                }

                Type warpSystemType = lmpAsm.GetType("LmpClient.Systems.Warp.WarpSystem", false);
                if (warpSystemType != null)
                {
                    warpSingletonProp = FindSingletonProperty(warpSystemType);
                    currentlyWarpingProp = warpSystemType.GetProperty("CurrentlyWarping", BindingFlags.Public | BindingFlags.Instance);
                    currentSubspaceProp = warpSystemType.GetProperty("CurrentSubspace", BindingFlags.Public | BindingFlags.Instance);
                }

                Type vesselProtoType = lmpAsm.GetType("LmpClient.Systems.VesselProtoSys.VesselProtoSystem", false);
                if (vesselProtoType != null)
                {
                    vesselProtoSingletonProp = FindSingletonProperty(vesselProtoType);
                    vesselProtosProp = vesselProtoType.GetProperty("VesselProtos", BindingFlags.Public | BindingFlags.Instance);
                }

                Type vesselPosType = lmpAsm.GetType("LmpClient.Systems.VesselPositionSys.VesselPositionSystem", false);
                if (vesselPosType != null)
                {
                    vesselPositionSingletonProp = FindSingletonProperty(vesselPosType);
                    vesselHavePosUpdatesMethod = vesselPosType.GetMethod("VesselHavePositionUpdatesQueued", new[] { typeof(Guid) });
                }

                InitializeLockEvents(lmpAsm);

                isLoaded = networkStateProp != null;
                if (isLoaded)
                {
                    string msg = "Detected LunaMultiplayer (LmpClient); reflection compat layer active.";
                    Debug.Log("[RuntimeWeld][LMP] " + msg);
                    BackgroundLogger.Log("LMP", msg);
                }
            }
            catch (Exception ex)
            {
                isLoaded = false;
                Debug.LogWarning("[RuntimeWeld][LMP] Disabled compat layer due to init error: " + ex.Message);
                BackgroundLogger.Log("WARN", "LMP compat init failed: " + ex.Message);
            }
        }

        private static void InitializeLockEvents(Assembly lmpAsm)
        {
            Type lockEventType = lmpAsm.GetType("LmpClient.Events.LockEvent", false);
            Type lockDefType = lmpAsm.GetType("LmpCommon.Locks.LockDefinition", false);
            if (lockEventType == null || lockDefType == null)
            {
                return;
            }

            lockDefTypeProp = lockDefType.GetProperty("Type", BindingFlags.Public | BindingFlags.Instance);
            lockDefVesselIdProp = lockDefType.GetProperty("VesselId", BindingFlags.Public | BindingFlags.Instance);
            lockDefPlayerNameProp = lockDefType.GetProperty("PlayerName", BindingFlags.Public | BindingFlags.Instance);

            FieldInfo acqField = lockEventType.GetField("onLockAcquire", BindingFlags.Public | BindingFlags.Static);
            FieldInfo relField = lockEventType.GetField("onLockRelease", BindingFlags.Public | BindingFlags.Static);
            if (acqField != null)
            {
                onLockAcquireEvent = acqField.GetValue(null);
                if (onLockAcquireEvent != null)
                {
                    onLockAcquireAdd = onLockAcquireEvent.GetType().GetMethod("Add", BindingFlags.Public | BindingFlags.Instance);
                    onLockAcquireRemove = onLockAcquireEvent.GetType().GetMethod("Remove", BindingFlags.Public | BindingFlags.Instance);
                    if (onLockAcquireAdd != null)
                    {
                        Type delegateType = onLockAcquireAdd.GetParameters()[0].ParameterType;
                        onLockAcquireDelegate = BuildObjectHandlerDelegate(delegateType, lockDefType, "HandleLockAcquired");
                    }
                }
            }

            if (relField != null)
            {
                onLockReleaseEvent = relField.GetValue(null);
                if (onLockReleaseEvent != null)
                {
                    onLockReleaseAdd = onLockReleaseEvent.GetType().GetMethod("Add", BindingFlags.Public | BindingFlags.Instance);
                    onLockReleaseRemove = onLockReleaseEvent.GetType().GetMethod("Remove", BindingFlags.Public | BindingFlags.Instance);
                    if (onLockReleaseAdd != null)
                    {
                        Type delegateType = onLockReleaseAdd.GetParameters()[0].ParameterType;
                        onLockReleaseDelegate = BuildObjectHandlerDelegate(delegateType, lockDefType, "HandleLockReleased");
                    }
                }
            }
        }

        private static Delegate BuildObjectHandlerDelegate(Type delegateType, Type argType, string handlerMethodName)
        {
            MethodInfo target = typeof(MultiplayerCompat).GetMethod(handlerMethodName, BindingFlags.NonPublic | BindingFlags.Static);
            if (target == null)
            {
                return null;
            }

            ParameterExpression param = Expression.Parameter(argType, "lockDef");
            UnaryExpression cast = Expression.Convert(param, typeof(object));
            MethodCallExpression call = Expression.Call(target, cast);
            return Expression.Lambda(delegateType, call, param).Compile();
        }

        private static PropertyInfo FindSingletonProperty(Type type)
        {
            Type current = type;
            while (current != null)
            {
                PropertyInfo prop = current.GetProperty("Singleton", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (prop != null)
                {
                    return prop;
                }

                current = current.BaseType;
            }

            return null;
        }

        private static Assembly FindAssembly(string simpleName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                try
                {
                    AssemblyName name = assemblies[i].GetName();
                    if (name != null && String.Equals(name.Name, simpleName, StringComparison.OrdinalIgnoreCase))
                    {
                        return assemblies[i];
                    }
                }
                catch
                {
                    // Ignore dynamic or unreadable assemblies.
                }
            }

            return null;
        }
    }
}
