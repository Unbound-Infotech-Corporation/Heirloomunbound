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
    private Action<byte[]>? _onPcm;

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

    public bool StartStream(Action<byte[]> onPcm)
    {
        Stop();
        try
        {
            _onPcm = onPcm;
            _capture = new WasapiCapture();
            _capture.DataAvailable += OnStream;
            _capture.StartRecording();
            return true;
        }
        catch (Exception)
        {
            Stop();
            return false;
        }
    }

    public void StopStream() => Stop();

    public byte[] Stop()
    {
        _onPcm = null;
        if (_capture is not null)
        {
            _capture.DataAvailable -= OnData;
            _capture.DataAvailable -= OnStream;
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

    private void OnStream(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _onPcm is null)
        {
            return;
        }

        var copy = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);
        _onPcm(copy);
    }
}
