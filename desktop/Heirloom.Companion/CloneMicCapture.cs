using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Heirloom.Companion;

/// <summary>Records a short wav for local Whisper. The bytes stay in memory.</summary>
internal sealed class CloneMicCapture : IDisposable
{
    private WasapiCapture? _capture;
    private WaveFileWriter? _writer;
    private MemoryStream? _stream;

    public bool Start()
    {
        Stop();
        try
        {
            _capture = new WasapiCapture();
            _stream = new MemoryStream();
            _writer = new WaveFileWriter(_stream, _capture.WaveFormat);
            _capture.DataAvailable += OnData;
            _capture.StartRecording();
            return true;
        }
        catch (Exception)
        {
            Stop();
            return false;
        }
    }

    public byte[] Stop()
    {
        if (_capture is not null)
        {
            _capture.DataAvailable -= OnData;
            try
            {
                _capture.StopRecording();
            }
            catch (Exception)
            {
                // The device can already be gone.
            }

            _capture.Dispose();
            _capture = null;
        }

        byte[] wav = [];
        if (_writer is not null && _stream is not null)
        {
            _writer.Dispose();
            _writer = null;
            wav = _stream.ToArray();
            _stream.Dispose();
            _stream = null;
        }

        return wav.Length > 44 ? wav : [];
    }

    public void Dispose() => Stop();

    private void OnData(object? sender, WaveInEventArgs e)
    {
        _writer?.Write(e.Buffer, 0, e.BytesRecorded);
    }
}
