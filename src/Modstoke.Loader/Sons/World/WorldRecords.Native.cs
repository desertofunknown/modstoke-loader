// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Il2CppInterop.Runtime.Injection;
using global::Sons.Gameplay.GameSetup;
using global::Sons.Save;
using SonsSdk;

namespace Modstoke.Sons;

public static partial class WorldRecords
{
    internal const string SerializedName = "ModstokeWorld";
    private static bool _initializationAttempted;
    // The game keeps weak references. Both wrappers must remain strongly rooted.
    private static WorldRecordSerializer _serializer;
    private static ISaveGameSerializer<ModSaveData> _nativeSerializer;

    internal static void Initialize()
    {
        if (_initializationAttempted) return;
        _initializationAttempted = true;
        try
        {
            _ownerThread = Environment.CurrentManagedThreadId;
            ClassInjector.RegisterTypeInIl2Cpp<ModSaveData>();
            ClassInjector.RegisterTypeInIl2Cpp<WorldRecordSerializer>(new()
            {
                Interfaces = new[] { typeof(ISaveGameSerializer<ModSaveData>) }
            });
            _serializer = new WorldRecordSerializer();
            _nativeSerializer = new ISaveGameSerializer<ModSaveData>(_serializer.Pointer);
            EnsureRegistered();
            GameRuntime.SceneChanged += OnScene;
            SdkEvents.OnGameStart.Subscribe(OnGameStarted);
            SdkEvents.OnWorldExited.Subscribe(OnWorldExited);
        }
        catch (Exception error)
        {
            _ownerThread = 0;
            ReportProblem("World record initialization failed", error);
        }
    }

    private static void EnsureRegistered()
    {
        if (_nativeSerializer == null) throw new InvalidOperationException("World record serializer is unavailable.");
        CheckNames(SaveGameManager._serializerQueue);
        if (SaveGameManager.TryGetInstance(out var manager) && manager != null && !manager.WasCollected && manager)
            CheckNames(manager._serializers);
        // Registration deduplicates by serializer identity; persistent=true does not retain it across managers.
        SaveGameManager.RegisterSerializer(_nativeSerializer);
    }

    private static void CheckNames(Il2CppSystem.Collections.Generic.List<IRegisteredSerializer> serializers)
    {
        if (serializers == null) return;
        for (var index = 0; index < serializers.Count; index++)
        {
            var entry = serializers[index];
            if (entry != null && entry.HasTarget && string.Equals(entry.Name, SerializedName, StringComparison.Ordinal)
                && !entry.Is(_serializer))
                throw new InvalidOperationException("Another serializer uses the ModstokeWorld save name.");
        }
    }

    private static void OnScene(global::Modstoke.Sons.SceneEvent scene)
    {
        if (Environment.CurrentManagedThreadId == _ownerThread && scene.Phase == "Loaded"
            && (scene.SceneKind == SceneKind.Title || scene.SceneKind == SceneKind.Loading))
            Reset(null);
    }

    private static void OnGameStarted()
    {
        if (CheckThread() != WorldRecordStatus.Success) return;
        try
        {
            // Scene entry and native Load own resets. This notification can occur
            // after deserialization and must not discard an already loaded world.
            _gameStarted = true;
        }
        catch (Exception error) { ReportProblem("World start could not be observed", error); }
    }

    private static void OnWorldExited()
    {
        if (Environment.CurrentManagedThreadId == _ownerThread) Reset(null);
    }

    internal static WorldRecordLoad BeforeNativeLoad(string directory, SaveGameType type)
    {
        if (CheckThread() != WorldRecordStatus.Success) return null;
        Reset(null);
        if (type == SaveGameType.MultiplayerClient) return null;
        _fromSave = true;
        var frame = new WorldRecordLoad { Directory = directory };
        _load = frame;
        try
        {
            EnsureRegistered();
            if (!SaveGameManager.TryGetInstance(out var manager) || manager == null || manager.WasCollected || !manager)
                throw new InvalidOperationException("Save manager is unavailable.");
            frame.Manager = manager.Pointer;
            frame.AbsenceProven = RecordsProvenAbsent(directory);
        }
        catch (Exception error) { frame.Faulted = true; ReportProblem("World record load could not start", error); }
        return frame;
    }

    internal static void AfterNativeLoad(WorldRecordLoad frame, bool success)
    {
        if (frame == null || Environment.CurrentManagedThreadId != _ownerThread) return;
        // Harmony can finalize an already completed load after a later postfix throws.
        if (frame.Completed) return;
        frame.Completed = true;
        if (!ReferenceEquals(frame, _load))
        {
            Reset("Overlapping world loads cannot share records.");
            _faulted = true;
            return;
        }
        _load = null;
        try
        {
            if (!success || !SaveGameManager.TryGetInstance(out var manager) || manager == null
                || manager.WasCollected || !manager || manager.Pointer != frame.Manager)
            {
                _faulted = true;
                _lastProblem = "The native world load did not complete on its original save manager.";
                return;
            }
            _manager = frame.Manager;
            _loadedDirectory = frame.Directory;
            if (!frame.Seen && !frame.AbsenceProven)
            {
                _faulted = true;
                _lastProblem = "The game skipped a possibly existing Modstoke world record; saves wait until it can be read from the save again.";
                _recoverable = true;
                if (!TryRecover()) RefusedSaves.Paused();
                return;
            }
            _faulted = frame.Faulted;
            _preservedData = frame.Faulted ? frame.RawData : null;
            if (frame.Faulted)
            {
                // Two inputs can't be told apart from the files either; anything else may read from the save now.
                _recoverable = _preservedData == null && !frame.Duplicate;
                if (_preservedData == null && !TryRecover()) RefusedSaves.Paused();
                return;
            }
            // A missing serializer entry is an older world with no records, not the previous world's data.
            _records = frame.Records ?? new Dictionary<string, string>(StringComparer.Ordinal);
            _revision = frame.Revision;
            _current = new WorldRecordContext(frame.Seen ? frame.WorldId : Guid.NewGuid(), _generation);
        }
        catch (Exception error) { _faulted = true; ReportProblem("World record load could not finish", error); }
    }

    internal static bool BeforeNativeSave(bool playerOnly, out WorldRecordSave frame)
    {
        frame = null;
        if (playerOnly || !_initializationAttempted) return true;
        try
        {
            if (CheckThread() != WorldRecordStatus.Success)
                throw new InvalidOperationException("World record save hooks are unavailable on this thread.");
            if (_load != null || _save != null) throw new InvalidOperationException("A world save or load is already active.");
            if (_faulted && _preservedData == null && !TryRecover())
                throw new InvalidOperationException("Unreadable world records must be recovered before saving.");
            EnsureRegistered();
            if (!SaveGameManager.TryGetInstance(out var manager) || manager == null || manager.WasCollected || !manager)
                throw new InvalidOperationException("The world save manager is unavailable.");
            if (_manager != IntPtr.Zero && manager.Pointer != _manager)
                throw new InvalidOperationException("The world save manager changed.");
            if (!_faulted && _current == null)
            {
                if (GameSetupManager.GameLoadedFromSave())
                    throw new InvalidOperationException("This world's load was not observed; reload before saving its records.");
                // Native world saves also include single player.
                _manager = manager.Pointer;
                _current = new WorldRecordContext(Guid.NewGuid(), _generation);
            }
            frame = new WorldRecordSave { Manager = manager.Pointer, Generation = _generation };
            _save = frame;
            LastSaveStatus = WorldRecordSaveStatus.None;
            return true;
        }
        catch (Exception error)
        {
            LastSaveStatus = WorldRecordSaveStatus.Refused;
            ReportProblem("Native world save refused to avoid losing Modstoke records", error);
            return false;
        }
    }

    internal static void AfterNativeSave(WorldRecordSave frame)
    {
        if (frame != null && ReferenceEquals(frame, _save)) _save = null;
    }

    internal static bool ShouldSerializeNative => Environment.CurrentManagedThreadId == _ownerThread
        && (_load != null || _save != null);

    internal static ModSaveData SerializeNative()
    {
        if (_save == null || _save.Generation != _generation || _save.Manager != _manager)
            throw new InvalidOperationException("No current native world save is active.");
        var json = _faulted ? _preservedData : Encode(_current.WorldId, _revision, _records);
        if (json == null) throw new InvalidOperationException("World records cannot be serialized.");
        var data = new ModSaveData(json);
        LastSaveStatus = _faulted ? WorldRecordSaveStatus.Preserved : WorldRecordSaveStatus.Serialized;
        return data;
    }

    internal static void DeserializeNative(string json)
    {
        var frame = _load;
        if (frame == null || Environment.CurrentManagedThreadId != _ownerThread) return;
        if (frame.Seen)
        {
            frame.Faulted = true;
            // One retained payload cannot preserve multiple conflicting inputs.
            frame.RawData = null;
            frame.Duplicate = true;
            _lastProblem = "Duplicate world record serializer input. Reload the world before saving.";
            return;
        }
        frame.Seen = true;
        try
        {
            var data = SaveGameManager.Deserialize<ModSaveData>(json);
            if (data == null) throw new InvalidOperationException("Missing native world record carrier.");
            frame.RawData = data.ModData.Get();
            Decode(frame.RawData, out frame.WorldId, out frame.Revision, out frame.Records);
        }
        catch (Exception error)
        {
            frame.Faulted = true;
            ReportProblem("Saved Modstoke world records could not be read", error);
        }
    }

    /// <summary>
    /// Reads the world's records straight from the save it loaded from, when the native load didn't hand them over: a
    /// sync tool or antivirus holding the file during the check, or an entry the game skipped. Records that decode come
    /// back; bytes that don't are kept and saved back untouched; a save proven to hold none starts empty. Mods waiting
    /// on <see cref="TryGetCurrent"/> then get the world. Tried after the load and again before each save.
    /// </summary>
    private static bool TryRecover()
    {
        if (!_recoverable || !_faulted || _preservedData != null || string.IsNullOrWhiteSpace(_loadedDirectory)) return false;
        try
        {
            var payload = ReadSavedPayload(_loadedDirectory);
            if (payload == null)
            {
                if (!RecordsProvenAbsent(_loadedDirectory)) return false;
                _records = new Dictionary<string, string>(StringComparer.Ordinal);
                _revision = 0;
                _current = new WorldRecordContext(Guid.NewGuid(), _generation);
            }
            else
            {
                var data = SaveGameManager.Deserialize<ModSaveData>(payload);
                var raw = data?.ModData.Get() ?? throw new InvalidOperationException("Missing native world record carrier.");
                try
                {
                    Decode(raw, out var worldId, out var revision, out var records);
                    _records = records;
                    _revision = revision;
                    _current = new WorldRecordContext(worldId, _generation);
                }
                catch (Exception error)
                {
                    // Kept as it is: saves go on and write these bytes back untouched, as for a load that couldn't read them.
                    _preservedData = raw;
                    _recoverable = false;
                    ReportProblem("World records read again from the save are unreadable and are kept as they are", error);
                    RefusedSaves.Recovered();
                    return true;
                }
            }
            _faulted = false;
            _recoverable = false;
            _lastProblem = null;
            Modstoke.Loader.RuntimeEntryPoint.LogSource?.LogInfo("Modstoke world records were read again from the save, so saving works.");
            RefusedSaves.Recovered();
            return true;
        }
        catch (Exception error)
        {
            ReportProblem("World records could not be read again from the save", error);
            return false;
        }
    }

    // The serializer's JSON as the game hands it over, from the places the game reads it: its own file in the archive,
    // the archive's main file, then the loose files the game falls back to. Null when none holds it.
    private static string ReadSavedPayload(string directory)
    {
        var uniqueName = SerializedName + "SaveData.json";
        var archivePath = Path.Combine(directory, "SaveData.zip");
        if (ExistsForInspection(archivePath))
        {
            using var archive = ZipFile.OpenRead(archivePath);
            foreach (var name in new[] { uniqueName, "SaveData.json" })
            {
                var entry = archive.GetEntry(name);
                if (entry == null) continue;
                using var stream = entry.Open();
                var payload = PayloadIn(stream, entry.Length);
                if (payload != null) return payload;
            }
        }
        foreach (var name in new[] { uniqueName, "SaveData.json" })
        {
            var path = Path.Combine(directory, name);
            if (!ExistsForInspection(path)) continue;
            using var stream = File.OpenRead(path);
            var payload = PayloadIn(stream, stream.Length);
            if (payload != null) return payload;
        }
        return null;
    }

    private static string PayloadIn(Stream stream, long length)
    {
        if (length <= 0 || length > 67108864) return null;
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 64 });
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("Data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty(SerializedName, out var payload) && payload.ValueKind == JsonValueKind.String
            ? payload.GetString()
            : null;
    }

    private static bool RecordsProvenAbsent(string directory)
    {
        // Native Load can succeed after skipping an unreadable serializer entry.
        // Only an independently confirmed absence permits a new empty record set.
        // Check loose files too: the game can fall back to them after a ZIP error.
        try
        {
            if (string.IsNullOrWhiteSpace(directory)) return false;
            var uniqueName = SerializedName + "SaveData.json";
            if (ExistsForInspection(Path.Combine(directory, uniqueName))) return false;
            var archivePath = Path.Combine(directory, "SaveData.zip");
            if (ExistsForInspection(archivePath))
            {
                using var archive = ZipFile.OpenRead(archivePath);
                if (archive.GetEntry(uniqueName) != null) return false;
                var main = archive.GetEntry("SaveData.json");
                if (main != null)
                {
                    using var stream = main.Open();
                    if (!EnvelopeProvesAbsence(stream, main.Length)) return false;
                }
            }
            var looseMain = Path.Combine(directory, "SaveData.json");
            if (ExistsForInspection(looseMain))
            {
                using var stream = File.OpenRead(looseMain);
                if (!EnvelopeProvesAbsence(stream, stream.Length)) return false;
            }
            return true;
        }
        catch (Exception error)
        {
            ReportProblem("Existing world record presence could not be established", error);
            return false;
        }
    }

    private static bool ExistsForInspection(string path)
    {
        // File.Exists also returns false for access errors, which is not absence.
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static bool EnvelopeProvesAbsence(Stream stream, long length)
    {
        // The stock main envelope can hold unrelated serializers. Avoid loading
        // an unbounded document merely to establish that our key is absent.
        if (length <= 0 || length > 67108864) return false;
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 64 });
        if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
        var foundData = false;
        foreach (var field in document.RootElement.EnumerateObject())
        {
            if (field.Name != "Data") continue;
            if (foundData || field.Value.ValueKind != JsonValueKind.Object) return false;
            foundData = true;
            foreach (var record in field.Value.EnumerateObject())
                if (record.Name == SerializedName) return false;
        }
        return foundData;
    }
}

internal sealed class WorldRecordLoad
{
    internal string Directory;
    internal bool Duplicate;
    internal IntPtr Manager;
    internal bool Completed;
    internal bool Seen;
    internal bool AbsenceProven;
    internal bool Faulted;
    internal string RawData;
    internal Guid WorldId;
    internal long Revision;
    internal Dictionary<string, string> Records;
}

internal sealed class WorldRecordSave
{
    internal IntPtr Manager;
    internal long Generation;
    internal bool Refused;
}

internal sealed class WorldRecordSerializer : Il2CppSystem.Object
{
    private string _pending;
    public WorldRecordSerializer(IntPtr pointer) : base(pointer) { }
    public WorldRecordSerializer() : base(ClassInjector.DerivedConstructorPointer<WorldRecordSerializer>()) =>
        ClassInjector.DerivedConstructorBody(this);
    public string SerializedName => WorldRecords.SerializedName;
    public bool UniqueFile => true;
    public bool ShouldSerialize => WorldRecords.ShouldSerializeNative;
    public bool IncludeInPlayerSave => false;
    public int ExecutionOrder => 6970;
    private Il2CppSystem.Func<string, ModSaveData> DeserializeOverrideAction => (Il2CppSystem.Func<string, ModSaveData>)Capture;
    private ModSaveData OnSerialize() => WorldRecords.SerializeNative();
    private ModSaveData Capture(string json) { _pending = json; return null; }
    private void OnDeserialize(ModSaveData ignored)
    {
        var json = _pending;
        _pending = null;
        WorldRecords.DeserializeNative(json);
    }
}
