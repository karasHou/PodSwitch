using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using PodSwitch.Core;

namespace PodSwitch.App.Platform;

/// <summary>Tracks active sessions on the default render device outside the UI and Core Audio callbacks.</summary>
internal sealed class WasapiAudioMonitor : IAudioMonitor
{
    // TrayApp owns Start and Stop on the UI thread. It never waits for WASAPI to finish.
    private Worker? _worker;

    public void Start(Action<SwitchEvent> onEvent)
    {
        if (_worker is not null) return;
        var worker = new Worker(onEvent);
        _worker = worker;
        worker.Start();
    }

    public void NotifyIfPlaying() => _worker?.NotifyIfPlaying();

    public void Stop()
    {
        var worker = _worker;
        _worker = null;
        worker?.Stop();
    }

    private sealed class Worker(Action<SwitchEvent> onEvent) : IMMNotificationClient, IAudioSessionEventsHandler
    {
        private const int StopDebounceMs = 750;

        private readonly AutoResetEvent _wake = new(initialState: true);
        private readonly ConcurrentQueue<(object Manager, IAudioSessionControl Session)> _newSessions = new();
        private readonly List<(string Id, AudioSessionControl Control)> _sessions = new();
        private int _stopped;
        private int _refreshEndpoint = 1;
        private int _notifyIfPlaying;

        // These fields and all WASAPI operations belong to the MTA worker.
        private MMDevice? _device;
        private AudioSessionManager? _sessionManager;
        private bool _isPlaying;
        private long? _stopAudioAt;

        public void Start()
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "PodSwitch audio monitor" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop()
        {
            Volatile.Write(ref _stopped, 1);
            Wake();
        }

        public void NotifyIfPlaying()
        {
            Interlocked.Exchange(ref _notifyIfPlaying, 1);
            Wake();
        }

        private void Run()
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var watchingEndpoint = false;
                try
                {
                    try
                    {
                        enumerator.RegisterEndpointNotificationCallback(this);
                        watchingEndpoint = true;
                    }
                    catch (COMException ex)
                    {
                        Trace.TraceWarning("Could not watch default audio endpoint changes: {0}", ex.Message);
                    }
                    while (Volatile.Read(ref _stopped) == 0)
                    {
                        var wait = _stopAudioAt is long due
                            ? (int)Math.Max(0, due - Environment.TickCount64)
                            : Timeout.Infinite;
                        _wake.WaitOne(wait);
                        if (Volatile.Read(ref _stopped) != 0) break;

                        var notify = Interlocked.Exchange(ref _notifyIfPlaying, 0) != 0;
                        if (Interlocked.Exchange(ref _refreshEndpoint, 0) != 0 || (notify && _sessionManager is null))
                            AttachToDefaultDevice(enumerator);

                        while (Volatile.Read(ref _stopped) == 0 && _newSessions.TryDequeue(out var entry))
                        {
                            if (ReferenceEquals(entry.Manager, _sessionManager))
                                TryAddSession(new AudioSessionControl(entry.Session));
                        }

                        UpdatePlaying(AnySessionActive(), notify);
                    }
                }
                finally
                {
                    DetachSessions();
                    if (watchingEndpoint) enumerator.UnregisterEndpointNotificationCallback(this);
                }
            }
            catch (Exception ex)
            {
                Trace.TraceError("WASAPI monitor stopped: {0}", ex);
            }
            finally
            {
                Volatile.Write(ref _stopped, 1);
                _wake.Dispose();
            }
        }

        private void AttachToDefaultDevice(MMDeviceEnumerator enumerator)
        {
            DetachSessions();
            try
            {
                if (!enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)) return;
                _device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _sessionManager = _device.AudioSessionManager;
                _sessionManager.OnSessionCreated += OnSessionCreated;
                var sessions = _sessionManager.Sessions;
                // Reading Count enables new-session notifications in WASAPI.
                var count = sessions.Count;
                for (var i = 0; i < count; i++) TryAddSession(sessions[i]);
            }
            catch (COMException ex)
            {
                Trace.TraceWarning("Could not attach to the default audio endpoint: {0}", ex.Message);
            }
        }

        private void TryAddSession(AudioSessionControl session)
        {
            try
            {
                var id = session.GetSessionInstanceIdentifier;
                if (!_sessions.Any(entry => entry.Id == id))
                {
                    session.RegisterEventClient(this);
                    _sessions.Add((id, session));
                    return;
                }
            }
            catch (COMException ex)
            {
                Trace.TraceWarning("Could not monitor an audio session: {0}", ex.Message);
            }
            DisposeSession(session);
        }

        private void DetachSessions()
        {
            foreach (var session in _sessions) DisposeSession(session.Control);
            _sessions.Clear();

            var manager = _sessionManager;
            _sessionManager = null;
            if (manager is not null) manager.OnSessionCreated -= OnSessionCreated;
            var device = _device;
            _device = null;
            if (device is null) return;
            try { device.Dispose(); }
            catch (COMException ex)
            {
                // NAudio's finalizers retry these COM calls and can throw again after an endpoint disappears.
                GC.SuppressFinalize(device);
                if (manager is not null) GC.SuppressFinalize(manager);
                Trace.TraceWarning("Could not detach from the previous audio endpoint: {0}", ex.Message);
            }
        }

        private static void DisposeSession(AudioSessionControl session)
        {
            try { session.Dispose(); }
            catch (COMException ex)
            {
                GC.SuppressFinalize(session);
                Trace.TraceWarning("Could not unregister an audio session: {0}", ex.Message);
            }
        }

        private bool AnySessionActive()
        {
            var active = false;
            for (var i = _sessions.Count - 1; i >= 0; i--)
            {
                var session = _sessions[i].Control;
                try
                {
                    var state = session.State;
                    if (state == AudioSessionState.AudioSessionStateActive) active = true;
                    if (state != AudioSessionState.AudioSessionStateExpired) continue;
                }
                catch (COMException ex)
                {
                    Trace.TraceWarning("Could not read an audio session: {0}", ex.Message);
                }
                _sessions.RemoveAt(i);
                DisposeSession(session);
            }
            return active;
        }

        private void UpdatePlaying(bool playing, bool notify)
        {
            if (Volatile.Read(ref _stopped) != 0) return;
            if (playing)
            {
                _stopAudioAt = null;
                if (notify || !_isPlaying) onEvent(new SwitchEvent.AudioStarted(Category.Media));
                _isPlaying = true;
            }
            else if (_isPlaying)
            {
                var now = Environment.TickCount64;
                _stopAudioAt ??= now + StopDebounceMs;
                if (now < _stopAudioAt.Value) return;
                _isPlaying = false;
                _stopAudioAt = null;
                onEvent(new SwitchEvent.AudioStopped());
            }
        }

        private void Wake()
        {
            try { _wake.Set(); }
            catch (ObjectDisposedException) { /* A late WASAPI callback raced worker shutdown. */ }
        }

        private void OnSessionCreated(object sender, IAudioSessionControl session)
        {
            if (Volatile.Read(ref _stopped) != 0) return;
            _newSessions.Enqueue((sender, session));
            Wake();
        }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow != DataFlow.Render || role != Role.Multimedia) return;
            Interlocked.Exchange(ref _refreshEndpoint, 1);
            Wake();
        }

        public void OnStateChanged(AudioSessionState state) => Wake();
        public void OnSessionDisconnected(AudioSessionDisconnectReason reason) => Wake();
        public void OnDeviceStateChanged(string deviceId, DeviceState state) { }
        public void OnDeviceAdded(string deviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }
        public void OnVolumeChanged(float volume, bool muted) { }
        public void OnDisplayNameChanged(string name) { }
        public void OnIconPathChanged(string path) { }
        public void OnChannelVolumeChanged(uint count, IntPtr volumes, uint index) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
    }
}
