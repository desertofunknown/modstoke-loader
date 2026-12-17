// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Modstoke.Diagnostics.Desktop;

namespace Modstoke.Diagnostics;

/// <summary>
/// What a player sees while the preloader and the Loader work, when the game's own window cannot draw: the loading
/// screen's composition (a picture under a deep veil, the mark and title on the left, a quiet progress line along the
/// foot) in a window of its own over the game, and before the game has a window, the same as a card in the middle of
/// the screen. The mark's ember catches as the title arrives and glows on while startup runs; if startup fails it goes
/// out and the screen says the game is starting without mods. It runs on its own thread, never takes focus or input,
/// and a failure here leaves the game starting without it.
/// </summary>
public static class StartupWindow
{
    private const string ClassName = "ModstokeStartupWindow", GameClass = "UnityWndClass", SlowDetail = "First start after an update";
    private const uint Popup = 0x80000000, TopMost = 0x8, ToolWindow = 0x80, NoActivate = 0x08000000, Layered = 0x80000,
        ClickThrough = 0x20;
    private const uint DestroyMessage = 0x2, CloseMessage = 0x10, QuitMessage = 0x12;
    private const uint NoSize = 0x1, NoMove = 0x2, NoActivateFlag = 0x10, ShowFlag = 0x40, HideFlag = 0x80;
    private const double GiveUpSeconds = 5 * 60, FrameSeconds = 1 / 75.0, LookSeconds = 0.25;
    // After startup the game still loads its first scene with its window frozen black for a few seconds, so the window
    // stays until the game's own window answers again, a few times running, and at most this long.
    private const double PingSeconds = 0.2, AnswerSeconds = 0.1, HandOverSeconds = 20;
    private const int Answers = 3;
    // The line's share for startup's own reports; the rest is the wait for the game's window.
    private const double Reported = 0.94;
    // The loading screen's own measures (LoadingView), in its design units: 860 to the height of a full screen. The card
    // counts fewer to its height, so its words stay legible on a smaller picture.
    private const float CoverUnits = 860, CardUnits = 640, CardShare = 0.42f;
    private const float Side = 60, BlockBottom = 110, BarBottom = 72, RowMiddle = 40, Radius = 12, Shadow = 34;
    private const float TitleSize = 52, LabelSize = 14, DetailSize = 19, TitleTracking = 0.02f, LabelTracking = 0.14f, Sheen = 180, Head = 56;
    private const float FadeIn = 0.45f, Linger = 0.6f, FadeOut = 0.75f, SheenSeconds = 2.6f, Follow = 0.18f;
    // When the game's window comes, the card fades out and the cover fades up over the window's black: one dip, not a jump.
    private const float CardOut = 0.18f, CoverIn = 0.35f;
    private const float CascadeDelay = 0.25f, CascadeGap = 0.06f, ArriveSeconds = 0.22f, Rise = 14, PhaseFade = 0.2f, PhaseRise = 4;
    private const float VeilShare = 0.52f, VeilStrength = 0.92f, WashStrength = 0.28f;
    private const uint Black = 0x050606, Ink = 0xECEBE6, Soft = 0xCFCCC3, Muted = 0xA9A69D;
    // The Modstoke mark (docs/assets/modstoke-mark.svg) in its own units: the amber M, its foot at 196 and its shoulders
    // at 91, and the ember over it. The M stands as tall as the title's capitals.
    private const uint Amber = 0xF2A64B, Ember = 0xED663E, Coal = 0x3A1A12;
    private const float MarkGap = 18, MarkFoot = 196, MarkShoulders = 91, MarkLeft = 48, MarkWidth = 160;
    private const float CatchSeconds = 0.9f, FlareSeconds = 0.7f, CoolSeconds = 1.6f, GlowStrength = 0.4f, EmberSeconds = 1 / 30f;
    // How long a failed start stays readable before it gives way to the game.
    private const double FailHoldSeconds = 8;
    // What a start says once a step has run well past its usual time, so a slow one doesn't look stuck.
    private const string StillWorking = "Still working. This start is taking longer than usual.";
    private const string FailStage = "Modstoke couldn't start", FailDetail = @"The game is starting without mods. Details are in BepInEx\LogOutput.log";
    private static readonly float[] MarkM = { 48, 196, 48, 91, 76, 91, 128, 143, 180, 91, 208, 91, 208, 196, 175, 196, 175, 143, 128, 188, 81, 143, 81, 196 };
    private static readonly float[] MarkEmber = { 110, 88, 132, 32, 155, 86, 132, 110 };
    // The glow round the ember, from its edge (0) to its middle (1): a soft falloff, as light from a coal.
    private static readonly float[] GlowFactors = { 0, 0.07f, 0.26f, 0.58f, 1 }, GlowPositions = { 0, 0.25f, 0.5f, 0.75f, 1 };

    private static readonly object Sync = new();
    private static readonly Stopwatch Clock = new();
    private static readonly StartupPace Pace = new();
    private static Native.WindowProcedure? _procedure;
    private static AnswerProcedure? _answer;
    private static Thread? _thread;
    private static string? _artDirectory, _userData;
    private static volatile string _stage = "Starting", _detail = "";
    private static volatile bool _finished, _failed;
    private static double _finishedAt, _reportedAt, _failedAt;

    // Everything below belongs to the window's thread.
    private static nint _window, _game, _frameDc, _frameBitmap, _frameBits, _frameImage, _frameCanvas, _still, _stillImage;
    private static nint _picture, _titleFont, _labelFont, _detailFont, _rowFormat, _detailFormat, _glyphFormat;
    private static float _focusX = 0.5f, _focusY = 0.4f, _unit = 1, _shown, _titleSize, _labelSize, _fadeIn = FadeIn;
    private static float _markScale, _markLeft, _markBase;
    private static int _x, _y, _width, _height, _left, _top, _cardWidth, _cardHeight, _textLeft;
    private static (int Left, int Top, int Right, int Bottom) _markBox, _markSent;
    private static double _openedAt = -1, _shownAt = -1, _litAt = -1, _paintedAt, _lookedAt = -1, _markAt = -1, _cardOutAt = -1;
    private static bool _visible, _covering, _settled, _placed, _calm, _saved, _pinging, _wholeOnly;
    private static double _pingAt, _handedAt = -1;
    private static int _answers;
    private static byte _alpha;
    private static Phase _stagePhase, _detailPhase;
    private static (string Reported, string Shown) _stageSeen, _detailSeen;
    private static readonly Dictionary<string, float[]> Advances = new(StringComparer.Ordinal);

    // A line of text and the one it replaced, crossfading.
    private struct Phase
    {
        internal string Now, Before;
        internal double Since;
    }

    /// <summary>Opens the window with a picture from <paramref name="artDirectory"/>. Later calls do nothing.</summary>
    public static void Show(string artDirectory)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Sync)
        {
            if (_thread != null) return;
            _artDirectory = artDirectory;
            _userData = Path.GetFullPath(Path.Combine(artDirectory, "..", "..", "..", "UserData"));
            Clock.Start();
            _thread = new Thread(Run) { IsBackground = true, Name = "Modstoke startup window" };
            _thread.Start();
        }
    }

    /// <summary>The stage startup is in, what it is working on (may be empty), and how far along it is from 0 to 1.</summary>
    public static void Report(string stage, string detail, double fraction) => Note(stage, detail, fraction, Seconds());

    /// <summary>Startup is over. The window fades once the game has had a moment to draw again.</summary>
    public static void Finish()
    {
        if (_finished) return;
        var now = Seconds();
        Pace.Note(Reported, now, false);
        Volatile.Write(ref _finishedAt, now);
        _finished = true;
    }

    /// <summary>
    /// Startup failed and the game goes on without mods. The screen says so, the line stops where it was, and it stays
    /// a few seconds longer than a finished start so it can be read. Reports after this are ignored.
    /// </summary>
    public static void Fail()
    {
        if (_finished) return;
        var now = Seconds();
        _stage = FailStage;
        _detail = FailDetail;
        Volatile.Write(ref _reportedAt, now);
        Volatile.Write(ref _failedAt, now);
        Volatile.Write(ref _finishedAt, now);
        _failed = true;
        _finished = true;
    }

    private static double Seconds() => Clock.Elapsed.TotalSeconds;

    private static void Note(string stage, string detail, double fraction, double seconds)
    {
        if (_finished) return;
        _stage = stage;
        _detail = detail;
        Volatile.Write(ref _reportedAt, seconds);
        Pace.Note(Math.Clamp(fraction, 0, 1) * Reported, seconds, detail.StartsWith(SlowDetail, StringComparison.Ordinal));
    }

    private static void Run()
    {
        nint graphics = 0;
        try
        {
            // Measured in the screen's own pixels, whatever the game's process has said about scaling yet.
            if (SetThreadDpiAwarenessContext(-4) == 0) SetThreadDpiAwarenessContext(-3);
            graphics = Prepare();
            if (graphics == 0) return;

            var instance = Native.GetModuleHandle(null);
            _procedure = Procedure;
            _answer = Answered;
            var windowClass = new Native.WindowClass
            {
                Size = (uint)Marshal.SizeOf<Native.WindowClass>(), Procedure = _procedure, Instance = instance,
                ClassName = ClassName
            };
            if (Native.RegisterClassEx(ref windowClass) == 0) return;
            _window = Native.CreateWindowEx(Layered | ClickThrough | TopMost | ToolWindow | NoActivate, ClassName,
                "Modstoke", Popup, 0, 0, 16, 16, 0, 0, instance, 0);
            if (_window == 0) return;

            while (true)
            {
                while (PeekMessage(out var message, 0, 0, 0, 1))
                {
                    if (message.Id == QuitMessage) return;
                    Native.TranslateMessage(ref message);
                    Native.DispatchMessage(ref message);
                }
                if (_window != 0 && !Tick()) Native.DestroyWindow(_window);
                // Paced by the desktop's own frames, so the line moves without judder; hidden, it only looks in now and then.
                if (!_visible || DwmFlush() != 0) Thread.Sleep(_visible ? 16 : 60);
            }
        }
        catch (Exception)
        {
            // The game starts the same without the window.
        }
        finally
        {
            Release();
            if (_picture != 0) GdipDisposeImage(_picture);
            foreach (var format in new[] { _rowFormat, _detailFormat, _glyphFormat })
                if (format != 0) GdipDeleteStringFormat(format);
            if (graphics != 0) GdiplusShutdown(graphics);
        }
    }

    // What the window needs before it can draw: GDI+, the language, the last start's pace and a picture.
    private static nint Prepare()
    {
        var start = new GdiplusStartupInput { Version = 1 };
        if (GdiplusStartup(out var graphics, ref start, 0) != 0) return 0;
        StartupText.Choose(_userData);
        Pace.Load(_userData);
        _calm = SystemParametersInfo(0x1042, 0, out var animated, 0) && animated == 0;
        LoadPicture();
        GdipStringFormatGetGenericTypographic(out var typographic);
        _rowFormat = Format(typographic, 1, 0x1000 | 0x4000 | 0x800);
        _detailFormat = Format(typographic, 1, 0x1000);
        GdipSetStringFormatTrimming(_detailFormat, 3);
        _glyphFormat = Format(typographic, 0, 0x1000 | 0x4000 | 0x800);
        return graphics;
    }

    private static nint Format(nint typographic, int lineAlign, int flags)
    {
        GdipCloneStringFormat(typographic, out var format);
        GdipSetStringFormatFlags(format, flags);
        GdipSetStringFormatLineAlign(format, lineAlign);
        return format;
    }

    // A picture at random, and the part of it that matters from the loading screen's own list (loading-art.json, where
    // startup-lake-day.jpg is loading-lake-day.dds).
    private static void LoadPicture()
    {
        try
        {
            if (_artDirectory == null || !Directory.Exists(_artDirectory)) return;
            var pictures = Directory.GetFiles(_artDirectory, "startup-*.jpg");
            if (pictures.Length == 0) return;
            var chosen = pictures[Random.Shared.Next(pictures.Length)];
            if (GdipLoadImageFromFile(chosen, out _picture) != 0) _picture = 0;
            var list = Path.Combine(_artDirectory, "loading-art.json");
            if (!File.Exists(list)) return;
            var name = "loading-" + Path.GetFileNameWithoutExtension(chosen).Substring("startup-".Length) + ".dds";
            using var document = JsonDocument.Parse(File.ReadAllBytes(list));
            foreach (var art in document.RootElement.GetProperty("art").EnumerateArray())
                if (art.GetProperty("file").GetString() == name && art.TryGetProperty("focus", out var focus))
                    (_focusX, _focusY) = (focus[0].GetSingle(), focus[1].GetSingle());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        {
            // The picture stays centred, or there is none and the veil is drawn on black.
        }
    }

    private static nint Procedure(nint window, uint message, nuint wParam, nint lParam)
    {
        switch (message)
        {
            case CloseMessage:
                return 0;
            case DestroyMessage:
                _window = 0;
                Native.PostQuitMessage(0);
                return 0;
        }
        return Native.DefWindowProc(window, message, wParam, lParam);
    }

    // One turn of the window's loop: false once it is done with.
    private static bool Tick()
    {
        var now = Seconds();
        if (now - Volatile.Read(ref _reportedAt) > GiveUpSeconds) return false; // a start that stopped reporting has failed
        // Finish writes the time before the flag, so the flag is read first.
        if (_finished && _handedAt < 0) Ping(now, Volatile.Read(ref _finishedAt));
        if (_handedAt >= 0 && !_saved)
        {
            _saved = true;
            // A failed start is no pace to follow.
            if (!_failed)
            {
                Pace.Note(1, _handedAt, false);
                Pace.Save(_handedAt);
            }
        }
        var handed = _handedAt >= 0 && _failed ? Math.Max(_handedAt, Volatile.Read(ref _failedAt) + FailHoldSeconds) : _handedAt;
        var leaving = handed >= 0 ? (now - handed - Linger) / FadeOut : 0;
        if (leaving >= 1) return false;

        Place(now);
        if (!_visible || now - _paintedAt < FrameSeconds) return true;
        if (_openedAt < 0) _openedAt = now;
        var arriving = Math.Clamp((now - _openedAt) / _fadeIn, 0, 1) * (1 - Math.Clamp(leaving, 0, 1));
        if (_cardOutAt >= 0 && !_covering) arriving *= 1 - Math.Clamp((now - _cardOutAt) / CardOut, 0, 1);
        var alpha = (byte)Math.Round(Smooth((float)arriving) * 255);
        var (top, bottom) = Paint(now);
        var whole = !_placed || alpha != _alpha;
        _alpha = alpha;
        Present(top, bottom, whole);
        if (!whole && _markSent.Bottom > _markSent.Top)
            Present(_markSent.Top, _markSent.Bottom, false, _markSent.Left, _markSent.Right);
        if (!_placed)
        {
            Native.SetWindowPos(_window, -1, 0, 0, 0, 0, NoSize | NoMove | NoActivateFlag | ShowFlag);
            _placed = true;
        }
        return true;
    }

    // Asks the game's window for nothing, a few times a second, without waiting: it answers once its thread takes messages
    // again, which is when it can draw. With no game window to ask, startup is handed over at once.
    private static void Ping(double now, double finishedAt)
    {
        if (_game == 0 || !IsWindow(_game) || now - finishedAt > HandOverSeconds)
        {
            _handedAt = now;
            return;
        }
        if (_pinging || now - _pingAt < PingSeconds) return;
        _pingAt = now;
        _pinging = SendMessageCallback(_game, 0, 0, 0, _answer!, 0);
    }

    private static void Answered(nint window, uint message, nuint data, nint result)
    {
        _pinging = false;
        var now = Seconds();
        _answers = now - _pingAt < AnswerSeconds ? _answers + 1 : 0;
        if (_answers >= Answers && _handedAt < 0) _handedAt = now;
    }

    // Covers the game's picture once the game has a window, and stays away while the game is minimized or another
    // program is in front. Until then it is a card in the middle of the main screen.
    private static void Place(double now)
    {
        var game = FindGameWindow(now);
        if (game != 0 && !_covering && _visible && _shownAt >= 0)
        {
            if (_cardOutAt < 0) _cardOutAt = now;
            if (now - _cardOutAt < CardOut) return;
        }
        var origin = default(Native.Point);
        int x, y, width, height, margin = 0;
        if (game != 0)
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out var owner);
            if (owner != (uint)Environment.ProcessId || IsIconic(game) || !Native.GetClientRect(game, out var client) || client.Right <= 0
                || client.Bottom <= 0 || !ClientToScreen(game, ref origin))
            {
                if (_visible) Native.SetWindowPos(_window, 0, 0, 0, 0, 0, NoSize | NoMove | NoActivateFlag | HideFlag);
                _visible = _placed = false;
                return;
            }
            (x, y, width, height) = (origin.X, origin.Y, client.Right, client.Bottom);
        }
        else
        {
            var cardHeight = (int)(GetSystemMetrics(1) * CardShare);
            margin = (int)MathF.Round(Shadow * cardHeight / CardUnits);
            (width, height) = (cardHeight * 16 / 9 + margin * 2, cardHeight + margin * 2);
            (x, y) = ((GetSystemMetrics(0) - width) / 2, (GetSystemMetrics(1) - height) / 2);
        }

        if (width != _width || height != _height || (game != 0) != _covering)
        {
            // The card becoming the cover fades up and arrives again rather than jumping; the ember, once lit, stays lit.
            if (_covering != (game != 0) || _shownAt < 0)
            {
                if (_shownAt >= 0) (_openedAt, _fadeIn, _cardOutAt) = (now, game != 0 ? CoverIn : FadeIn, -1);
                _shownAt = now;
                if (_litAt < 0) _litAt = now;
                _settled = false;
            }
            Layout(width, height, margin);
            _placed = false;
        }
        else if (x != _x || y != _y)
            _placed = false;
        (_x, _y) = (x, y);
        _visible = true;
    }

    // The game's own window, Unity's, not the desktop console's or another in the process; looked for a few times a second.
    private static nint FindGameWindow(double now)
    {
        if (_game != 0 && IsWindow(_game) && IsWindowVisible(_game)) return _game;
        if (now - _lookedAt < LookSeconds) return 0;
        _lookedAt = now;
        _game = 0;
        var process = (uint)Environment.ProcessId;
        var name = new char[32];
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window)) return true;
            GetWindowThreadProcessId(window, out var owner);
            if (owner != process) return true;
            var length = GetClassName(window, name, name.Length);
            if (!name.AsSpan(0, Math.Max(0, length)).SequenceEqual(GameClass)) return true;
            _game = window;
            return false;
        }, 0);
        return _game;
    }

    // The surfaces for a size, and the still part painted once: the picture, its veils, and on the card its rounded
    // edge and shadow. The title joins it once it has arrived.
    private static void Layout(int width, int height, int margin)
    {
        Release();
        var covering = margin == 0;
        (_width, _height, _covering) = (width, height, covering);
        (_left, _top, _cardWidth, _cardHeight) = (margin, margin, width - margin * 2, height - margin * 2);
        _unit = _cardHeight / (covering ? CoverUnits : CardUnits);

        var header = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
        var screen = GetDC(0);
        _frameDc = CreateCompatibleDC(screen);
        ReleaseDC(0, screen);
        _frameBitmap = CreateDIBSection(_frameDc, ref header, 0, out _frameBits, 0, 0);
        Native.SelectObject(_frameDc, _frameBitmap);
        GdipCreateBitmapFromScan0(width, height, width * 4, PremultipliedArgb, _frameBits, out _frameImage);
        GdipGetImageGraphicsContext(_frameImage, out _frameCanvas);
        Quality(_frameCanvas);
        unsafe { _still = (nint)NativeMemory.AllocZeroed((nuint)(width * height * 4)); }
        GdipCreateBitmapFromScan0(width, height, width * 4, PremultipliedArgb, _still, out _stillImage);

        _titleSize = Math.Max(28, TitleSize * _unit);
        _labelSize = Math.Max(11, LabelSize * _unit);
        var (labelFace, labelBold) = StartupText.Face(true);
        var (detailFace, detailBold) = StartupText.Face(false);
        _titleFont = CreateFont(new[] { "Bahnschrift SemiBold", "Segoe UI Semibold" }, false, _titleSize);
        _labelFont = CreateFont(new[] { labelFace, "Bahnschrift SemiBold", "Segoe UI Semibold" }, labelBold, _labelSize);
        _detailFont = CreateFont(new[] { detailFace, "Segoe UI" }, detailBold, Math.Max(13, DetailSize * _unit));
        Advances.Clear();
        PlaceMark();

        GdipGetImageGraphicsContext(_stillImage, out var canvas);
        Quality(canvas);
        GdipGraphicsClear(canvas, 0);
        if (covering) Backdrop(canvas, 0, 0, width, height);
        else Card(canvas);
        if (_settled) Title(canvas, 1, 1, 0, 0, mark: false);
        GdipDeleteGraphics(canvas);
        Copy(0, height, 0, width);
    }

    private static void Card(nint canvas)
    {
        var radius = Radius * _unit;
        // A soft shadow a little below the card: layers of faint black, each a step further in, deepest under the edge.
        const int layers = 16;
        var drop = 6 * _unit;
        for (var i = 0; i < layers; i++)
        {
            var spread = (_left - drop) * (1 - i / (float)layers);
            Rounded(canvas, Argb(0, 0.022f), _left - spread, _top - spread + drop, _cardWidth + spread * 2, _cardHeight + spread * 2,
                radius + spread);
        }
        GdipCreateBitmapFromScan0(_cardWidth, _cardHeight, 0, PremultipliedArgb, 0, out var face);
        GdipGetImageGraphicsContext(face, out var inside);
        Quality(inside);
        Backdrop(inside, 0, 0, _cardWidth, _cardHeight);
        GdipDeleteGraphics(inside);
        GdipCreateTexture(face, 4, out var texture);
        GdipTranslateTextureTransform(texture, _left, _top, 1);
        var path = RoundedPath(_left, _top, _cardWidth, _cardHeight, radius);
        GdipFillPath(canvas, texture, path);
        GdipCreatePen1(Argb(Ink, 0.1f), 1, 2, out var pen);
        GdipDeletePath(path);
        path = RoundedPath(_left + 0.5f, _top + 0.5f, _cardWidth - 1, _cardHeight - 1, radius - 0.5f);
        GdipDrawPath(canvas, pen, path);
        GdipDeletePen(pen);
        GdipDeletePath(path);
        GdipDeleteBrush(texture);
        GdipDisposeImage(face);
    }

    // The picture filling the frame around its focus, the veil deepening toward the foot and the wash along the left
    // that the loading screen lays over its art.
    private static void Backdrop(nint canvas, int x, int y, int width, int height)
    {
        Fill(canvas, x, y, width, height, Argb(Black, 1));
        if (_picture != 0)
        {
            GdipGetImageWidth(_picture, out var pictureWidth);
            GdipGetImageHeight(_picture, out var pictureHeight);
            var scale = Math.Max(width / (float)pictureWidth, height / (float)pictureHeight);
            var sourceWidth = width / scale;
            var sourceHeight = height / scale;
            var sourceX = Math.Clamp(_focusX * pictureWidth - sourceWidth / 2, 0, pictureWidth - sourceWidth);
            var sourceY = Math.Clamp(_focusY * pictureHeight - sourceHeight / 2, 0, pictureHeight - sourceHeight);
            GdipDrawImageRectRect(canvas, _picture, x, y, width, height, sourceX, sourceY, sourceWidth, sourceHeight, 2, 0, 0, 0);
        }
        var veil = (int)(height * VeilShare);
        Ramp(canvas, x, y + height - veil, width, veil, vertical: true, VeilStrength);
        Ramp(canvas, x, y, width / 2, height, vertical: false, WashStrength);
    }

    // Black easing from strength at the bottom (or left) edge to nothing, as the loading screen's veils do.
    private static void Ramp(nint canvas, int x, int y, int width, int height, bool vertical, float strength)
    {
        const int stops = 9;
        var colors = new uint[stops];
        var positions = new float[stops];
        for (var i = 0; i < stops; i++)
        {
            var t = i / (stops - 1f);
            var fromEdge = vertical ? 1 - t : t;
            positions[i] = t;
            colors[i] = Argb(Black, strength * (1 - Smooth(fromEdge)));
        }
        Gradient(canvas, x, y, width, height, vertical, colors, positions);
    }

    // Where the mark stands: its M as tall as the title's capitals, measured from the title font's own M, with its foot
    // on the title's baseline, and the box its ember's glow paints in once the block has arrived.
    private static void PlaceMark()
    {
        var (capital, baseline) = InkRows(_titleFont, "M", _titleSize);
        _markScale = Math.Max(0.05f, (baseline - capital) / (MarkFoot - MarkShoulders));
        _markLeft = _left + U(Side);
        _textLeft = (int)MathF.Round(_markLeft + MarkWidth * _markScale + U(MarkGap));
        var titleTop = _top + _cardHeight - U(BlockBottom + 34) - U(70);
        _markBase = titleTop + U(70) - Measure(_titleFont, "MODSTOKE")[^1] + baseline;
        var (x, y, rx, ry) = GlowArea(0);
        _markBox = (Math.Max(0, (int)MathF.Floor(Math.Min(MarkX(MarkLeft), x - rx)) - 2), Math.Max(0, (int)MathF.Floor(y - ry) - 2),
            Math.Min(_width, (int)MathF.Ceiling(Math.Max(MarkX(MarkLeft + MarkWidth), x + rx)) + 2),
            Math.Min(_height, (int)MathF.Ceiling(MarkY(MarkFoot, 0)) + 2));
    }

    // The eyebrow over the title and the title, each shown this much while it arrives from below its rest by up to rise,
    // and the mark beside them arriving with the title.
    private static void Title(nint canvas, float eyebrowShown, float titleShown, float rise, double now, bool mark)
    {
        var titleBottom = _top + _cardHeight - U(BlockBottom + 34);
        var eyebrowTop = titleBottom - U(70) - U(22) + Lift(eyebrowShown) * rise;
        Label(canvas, StartupText.Of("Starting up").ToUpper(StartupText.Culture), Argb(Muted, eyebrowShown), _textLeft, eyebrowTop, U(22));
        var titleTop = titleBottom - U(70) + Lift(titleShown) * rise;
        Tracked(canvas, "MODSTOKE", _titleFont, 2, TitleTracking * _titleSize, Argb(Ink, titleShown), _textLeft - U(2), titleTop, U(70));
        if (mark) Mark(canvas, now, titleShown, Lift(titleShown) * rise);
    }

    // The mark, raised by lift: the ember's glow, the M over it, then the ember, its colour from a cold coal to burning.
    private static void Mark(nint canvas, double now, float shown, float lift)
    {
        if (shown <= 0.004f || _markScale <= 0) return;
        var (heat, glow) = Heat(now);
        if (glow > 0.01f)
        {
            var (x, y, rx, ry) = GlowArea(lift);
            GdipCreatePath(0, out var path);
            GdipAddPathEllipse(path, x - rx, y - ry, rx * 2, ry * 2);
            if (GdipCreatePathGradientFromPath(path, out var brush) == 0)
            {
                GdipSetPathGradientCenterColor(brush, Argb(Ember, Math.Min(1, GlowStrength * glow) * shown));
                var surround = new[] { Argb(Ember, 0) };
                var count = surround.Length;
                GdipSetPathGradientSurroundColorsWithCount(brush, surround, ref count);
                GdipSetPathGradientBlend(brush, GlowFactors, GlowPositions, GlowFactors.Length);
                GdipFillPath(canvas, brush, path);
                GdipDeleteBrush(brush);
            }
            GdipDeletePath(path);
        }
        Polygon(canvas, MarkM, Argb(Amber, shown), lift);
        Polygon(canvas, MarkEmber, Argb(Mix(Coal, Ember, heat), shown), lift);
    }

    // How hot the ember is (0 a cold coal, 1 burning) and how bright its glow. It catches over the first moments, flares
    // once, then breathes slowly and unevenly, as a coal does; with motion turned down in Windows it simply burns. A
    // failed start lets it go out.
    private static (float Heat, float Glow) Heat(double now)
    {
        float heat = 1, glow = 1;
        if (!_calm)
        {
            var lit = (float)(now - (_litAt < 0 ? now : _litAt)) - CascadeDelay - CascadeGap;
            var caught = Math.Clamp(lit / CatchSeconds, 0, 1);
            heat = Smooth(caught);
            var flare = lit < CatchSeconds ? caught * caught : MathF.Exp(-(lit - CatchSeconds) / FlareSeconds);
            var t = (float)now;
            var breath = 0.07f * MathF.Sin(t * 2 * MathF.PI / 3.1f) + 0.035f * MathF.Sin(t * 2 * MathF.PI / 1.27f + 1.3f);
            glow = heat * (1 + 0.4f * flare + breath * heat);
        }
        if (_failed)
        {
            var cooled = Smooth(Math.Clamp((float)(now - Volatile.Read(ref _failedAt)) / CoolSeconds, 0, 1));
            heat *= 1 - 0.85f * cooled;
            glow *= 1 - cooled;
        }
        return (heat, glow);
    }

    // The glow's middle and radii: round the ember, reaching a little past the M's shoulders.
    private static (float X, float Y, float RadiusX, float RadiusY) GlowArea(float lift)
        => (MarkX(132), MarkY(70, lift), 66 * _markScale, 74 * _markScale);

    private static float MarkX(float x) => _markLeft + (x - MarkLeft) * _markScale;

    private static float MarkY(float y, float lift) => _markBase - (MarkFoot - y) * _markScale + lift;

    private static void Polygon(nint canvas, float[] shape, uint color, float lift)
    {
        var points = new float[shape.Length];
        for (var i = 0; i < shape.Length; i += 2)
        {
            points[i] = MarkX(shape[i]);
            points[i + 1] = MarkY(shape[i + 1], lift);
        }
        GdipCreateSolidFill(color, out var brush);
        GdipFillPolygon(canvas, brush, points, shape.Length / 2, 0);
        GdipDeleteBrush(brush);
    }

    // Where a letter's ink begins and ends below the top it is set from: for an M, the capital line and the baseline.
    // Drawn once into a scrap of memory and read back, so it holds for whichever face the system had.
    private static (float Top, float Bottom) InkRows(nint font, string letter, float size)
    {
        var side = (int)MathF.Ceiling(size * 2) + 4;
        nint bits, bitmap = 0, canvas = 0;
        unsafe { bits = (nint)NativeMemory.AllocZeroed((nuint)(side * side * 4)); }
        try
        {
            if (GdipCreateBitmapFromScan0(side, side, side * 4, PremultipliedArgb, bits, out bitmap) != 0
                || GdipGetImageGraphicsContext(bitmap, out canvas) != 0)
                return (size * 0.25f, size * 0.95f);
            Quality(canvas);
            Text(canvas, letter, font, _glyphFormat, Argb(0xFFFFFF, 1), 0, 0, side, side);
            GdipFlush(canvas, 1);
            int first = -1, last = -1;
            unsafe
            {
                var pixels = (byte*)bits;
                for (var row = 0; row < side; row++)
                    for (var column = 0; column < side; column++)
                        if (pixels[(row * side + column) * 4 + 3] >= 128)
                        {
                            if (first < 0) first = row;
                            last = row;
                            break;
                        }
            }
            return first < 0 ? (size * 0.25f, size * 0.95f) : (first, last + 1);
        }
        finally
        {
            if (canvas != 0) GdipDeleteGraphics(canvas);
            if (bitmap != 0) GdipDisposeImage(bitmap);
            unsafe { NativeMemory.Free((void*)bits); }
        }
    }

    private static uint Mix(uint from, uint to, float t)
    {
        uint Channel(int shift) => (uint)Math.Round((from >> shift & 0xFF) + ((to >> shift & 0xFF) - (float)(from >> shift & 0xFF)) * Math.Clamp(t, 0, 1));
        return Channel(16) << 16 | Channel(8) << 8 | Channel(0);
    }

    // The moving part, painted over a copy of the still part: what is being worked on, the progress line and the stage
    // under it, and while the block arrives, the title and mark too; once it has arrived, the mark in its own box as its
    // ember breathes. Returns the rows it changed, and leaves the mark's box in _markSent when that was painted.
    private static (int Top, int Bottom) Paint(double now)
    {
        var elapsed = _paintedAt > 0 ? now - _paintedAt : 0;
        _paintedAt = now;
        _markSent = default;
        var arrived = (float)(now - _shownAt - CascadeDelay);
        var settling = !_settled && arrived >= 4 * CascadeGap + ArriveSeconds;
        if (settling)
        {
            GdipGetImageGraphicsContext(_stillImage, out var still);
            Quality(still);
            Title(still, 1, 1, 0, now, mark: false);
            GdipDeleteGraphics(still);
            _settled = true;
        }

        var left = _left + U(Side);
        var track = _cardWidth - U(Side) * 2;
        var bottom = _top + _cardHeight;
        var reported = _detail.Length == 0 && !_failed && Pace.Overdue(now) ? StillWorking : _detail;
        var detail = Shift(ref _detailPhase, Words(reported, ref _detailSeen, false), now);
        var stage = Shift(ref _stagePhase, Words(_stage, ref _stageSeen, true), now);
        var barShown = Arrival(arrived, 3);
        var barTop = bottom - U(BarBottom) + (int)(Lift(barShown) * U(Rise));
        var thickness = Math.Max(2, U(2));
        // Once the block has arrived and its words have stopped changing, only the line's rows are painted and sent.
        var quiet = _settled && !settling && Quiet(detail, now) && Quiet(stage, now);
        var (top, end) = quiet
            ? (barTop - 1, barTop + thickness + 1)
            : ((_settled && !settling ? bottom - U(BlockBottom + 30) : bottom - U(BlockBottom + 34 + 70 + 22)) - U(Rise) - 2,
                bottom - U(RowMiddle) + U(16));
        Copy(top, end, _left, _cardWidth);
        GdipSetClipRectI(_frameCanvas, _left, top, _cardWidth, end - top, 0);
        if (!quiet)
        {
            if (!_settled) Title(_frameCanvas, Arrival(arrived, 0), Arrival(arrived, 1), U(Rise), now, mark: true);
            var detailShown = Arrival(arrived, 2);
            Crossfade(detail, label: false, now, detailShown, left, bottom - U(BlockBottom + 30) + Lift(detailShown) * U(Rise), track, U(30));
            var stageShown = Arrival(arrived, 4);
            Crossfade(stage, label: true, now, stageShown, left, bottom - U(RowMiddle + 12) + Lift(stageShown) * U(Rise), track, U(24));
        }

        // A failed start's line stops where it was, in the ember's colour.
        var target = _failed ? _shown : (float)Pace.Position(now);
        _shown = Math.Max(_shown, _shown + (target - _shown) * (1 - MathF.Exp(-(float)elapsed / Follow)));
        Fill(_frameCanvas, left, barTop, track, thickness, Argb(Ink, 0.14f * barShown));
        var filled = (int)(track * Math.Clamp(_shown, 0, 1));
        Fill(_frameCanvas, left, barTop, filled, thickness, _failed ? Argb(Ember, 0.9f * barShown) : Argb(Ink, 0.9f * barShown));
        if (filled > 0 && !_failed)
        {
            // The head of the line is brightest, so a fill that has slowed still shows where it is.
            var head = Math.Min(filled, U(Head));
            Gradient(_frameCanvas, left + filled - head, barTop, head, thickness, vertical: false,
                new[] { Argb(0xFFFFFF, 0), Argb(0xFFFFFF, 0.55f * barShown) }, new[] { 0f, 1f });
            if (!_calm)
            {
                // The sheen runs along the fill, as on the loading screen, so a stage that reports nothing for a while
                // still shows the game is alive.
                var band = U(Sheen);
                var phase = (float)(now % SheenSeconds / SheenSeconds);
                var at = left - band + (int)((filled + band) * Smooth(phase));
                var from = Math.Max(left, at);
                var to = Math.Min(left + filled, at + band);
                if (to > from)
                    Gradient(_frameCanvas, from, barTop, to - from, thickness, vertical: false,
                        new[] { Argb(0xFFFFFF, 0), Argb(0xFFFFFF, 0.5f * barShown), Argb(0xFFFFFF, 0) }, new[] { 0f, 0.5f, 1f }, at, band);
            }
        }

        GdipResetClip(_frameCanvas);

        // A few dozen times a second, and whenever the rows just copied reached into it.
        var box = _markBox;
        if (_settled && box.Right > box.Left && box.Bottom > box.Top && (now - _markAt >= EmberSeconds || top < box.Bottom && end > box.Top))
        {
            _markAt = now;
            Copy(box.Top, box.Bottom, box.Left, box.Right - box.Left);
            GdipSetClipRectI(_frameCanvas, box.Left, box.Top, box.Right - box.Left, box.Bottom - box.Top, 0);
            Mark(_frameCanvas, now, 1, 0);
            GdipResetClip(_frameCanvas);
            _markSent = box;
        }
        GdipFlush(_frameCanvas, 1);
        return (Math.Max(0, top), Math.Min(_height, end));
    }

    // A report's words in the player's language, worked out again only when the report changes.
    private static string Words(string reported, ref (string Reported, string Shown) seen, bool capitals)
    {
        if (!ReferenceEquals(reported, seen.Reported))
        {
            var words = StartupText.Of(reported);
            seen = (reported, capitals ? words.ToUpper(StartupText.Culture) : words);
        }
        return seen.Shown;
    }

    // Whether a line has finished changing, with a frame to spare so its last step is painted.
    private static bool Quiet(Phase phase, double now) => phase.Since < 0 || now - phase.Since > PhaseFade * 1.5f + 0.05;

    // Starts a crossfade when the text changes. Returns the phase as it stands.
    private static Phase Shift(ref Phase phase, string text, double now)
    {
        if (phase.Now == null) phase = new Phase { Now = text, Before = "", Since = -1 };
        else if (!string.Equals(phase.Now, text, StringComparison.Ordinal))
            phase = new Phase { Now = text, Before = phase.Now, Since = now };
        return phase;
    }

    // The text it replaced fades, then the new one rises into place, as one short beat rather than two lines over each other.
    private static void Crossfade(Phase phase, bool label, double now, float shown, int x, float top, int width, int height)
    {
        var t = phase.Since < 0 ? 1 : (float)Math.Clamp((now - phase.Since) / (PhaseFade * 1.5f), 0, 1);
        var leaving = Smooth(Math.Clamp(t / 0.45f, 0, 1));
        var arriving = Smooth(Math.Clamp((t - 0.35f) / 0.65f, 0, 1));
        if (leaving < 1 && phase.Before.Length > 0) Line(phase.Before, label, shown * (1 - leaving), x, top, width, height);
        if (phase.Now.Length > 0) Line(phase.Now, label, shown * arriving, x, top + (_calm ? 0 : (1 - arriving) * U(PhaseRise)), width, height);
    }

    private static void Line(string text, bool label, float shown, int x, float top, int width, int height)
    {
        if (shown <= 0.004f) return;
        if (label) Label(_frameCanvas, text, Argb(_failed ? Ember : Muted, shown), x, top, height);
        else Text(_frameCanvas, text, _detailFont, _detailFormat, Argb(Soft, shown), x, top, width, height);
    }

    // Small capitals set apart by the loading screen's spacing.
    private static void Label(nint canvas, string text, uint color, float x, float top, float height)
    {
        if (StartupText.Spaced) Tracked(canvas, text, _labelFont, 1, LabelTracking * _labelSize, color, x, top, height);
        else Text(canvas, text, _labelFont, _rowFormat, color, x, top, 4000, height);
    }

    // Text spaced out by tracking, a letter at a time, since GDI+ has none of its own. Each letter is set from the top
    // of its line and the line placed here (0 top, 1 middle, 2 bottom of the row): centred or bottom-aligned in a cell
    // no wider than itself, GDI+ lifts letters that overhang it, a T or an A.
    private static void Tracked(nint canvas, string text, nint font, int align, float tracking, uint color, float x, float top, float height)
    {
        var advances = Measure(font, text);
        var y = top + (height - advances[^1]) * align / 2;
        GdipCreateSolidFill(color, out var brush);
        for (var i = 0; i < text.Length; i++)
        {
            var cell = new GdiRectF { X = x, Y = y, Width = advances[i] + tracking + 4, Height = advances[^1] + 4 };
            if (!char.IsWhiteSpace(text[i])) GdipDrawString(canvas, text.Substring(i, 1), 1, font, ref cell, _glyphFormat, brush);
            x += advances[i] + tracking;
        }
        GdipDeleteBrush(brush);
    }

    // Each letter's advance in a font, and last the line's height, measured once.
    private static float[] Measure(nint font, string text)
    {
        var key = font.ToString("x") + "\n" + text;
        if (Advances.TryGetValue(key, out var advances)) return advances;
        advances = new float[text.Length + 1];
        var area = new GdiRectF { Width = 4000, Height = 4000 };
        for (var i = 0; i < text.Length; i++)
        {
            GdipMeasureString(_frameCanvas, text.Substring(i, 1), 1, font, ref area, _glyphFormat, out var bounds, out _, out _);
            advances[i] = bounds.Width;
            advances[^1] = Math.Max(advances[^1], bounds.Height);
        }
        Advances[key] = advances;
        return advances;
    }

    // Sends the frame to the screen: the changed rows only (between two columns, if given), with the window's place and
    // size given every time, which a partial update needs. Should Windows refuse the partial one, every frame after goes
    // whole.
    private static void Present(int top, int bottom, bool whole, int left = 0, int right = -1)
    {
        if (!whole && bottom <= top) return;
        unsafe
        {
            var blend = new BlendFunction { Alpha = _alpha, Format = 1 };
            var source = default(Native.Point);
            var at = new Native.Point { X = _x, Y = _y };
            var size = new Size { Width = _width, Height = _height };
            var dirty = new Native.Rect(left, top, right < 0 ? _width : right, bottom);
            var info = new LayeredInfo
            {
                Size = (uint)sizeof(LayeredInfo), Destination = (nint)(&at), WindowSize = (nint)(&size), Source = _frameDc,
                SourcePoint = (nint)(&source), Blend = (nint)(&blend), Flags = 2
            };
            if (!whole && !_wholeOnly)
            {
                info.Dirty = (nint)(&dirty);
                if (UpdateLayeredWindowIndirect(_window, ref info)) return;
                _wholeOnly = true;
                info.Dirty = 0;
            }
            UpdateLayeredWindowIndirect(_window, ref info);
        }
    }

    // Rows of the still part copied into the frame, between two columns.
    private static void Copy(int top, int bottom, int left, int width)
    {
        if (_still == 0 || _frameBits == 0) return;
        top = Math.Max(0, top);
        bottom = Math.Min(_height, bottom);
        unsafe
        {
            for (var row = top; row < bottom; row++)
            {
                var offset = ((long)row * _width + left) * 4;
                Buffer.MemoryCopy((byte*)_still + offset, (byte*)_frameBits + offset, width * 4L, width * 4L);
            }
        }
    }

    private static void Release()
    {
        if (_frameCanvas != 0) GdipDeleteGraphics(_frameCanvas);
        if (_frameImage != 0) GdipDisposeImage(_frameImage);
        if (_stillImage != 0) GdipDisposeImage(_stillImage);
        if (_frameDc != 0) DeleteDC(_frameDc);
        if (_frameBitmap != 0) Native.DeleteObject(_frameBitmap);
        unsafe { if (_still != 0) NativeMemory.Free((void*)_still); }
        foreach (var font in new[] { _titleFont, _labelFont, _detailFont })
            if (font != 0) GdipDeleteFont(font);
        _frameCanvas = _frameImage = _stillImage = _frameDc = _frameBitmap = _frameBits = _still = 0;
        _titleFont = _labelFont = _detailFont = 0;
    }

    private static void Quality(nint canvas)
    {
        GdipSetSmoothingMode(canvas, 4);
        GdipSetInterpolationMode(canvas, 7);
        GdipSetPixelOffsetMode(canvas, 2);
        // Plain antialiasing: ClearType's colour fringes would be wrong on a surface with its own transparency.
        GdipSetTextRenderingHint(canvas, 4);
    }

    // The first face of the list the system has.
    private static nint CreateFont(string[] faces, bool bold, float pixels)
    {
        nint family = 0;
        foreach (var face in faces)
            if (GdipCreateFontFamilyFromName(face, 0, out family) == 0) break;
            else family = 0;
        if (family == 0) GdipGetGenericFontFamilySansSerif(out family);
        GdipCreateFont(family, pixels, bold ? 1 : 0, 2, out var font);
        GdipDeleteFontFamily(family);
        return font;
    }

    private static void Fill(nint canvas, int x, int y, int width, int height, uint color)
    {
        if (width <= 0 || height <= 0) return;
        GdipCreateSolidFill(color, out var brush);
        GdipFillRectangleI(canvas, brush, x, y, width, height);
        GdipDeleteBrush(brush);
    }

    // A strip easing between colours along its length. With brushStart the colours run from there over brushLength, so
    // a part of a wider band can be painted.
    private static void Gradient(nint canvas, int x, int y, int width, int height, bool vertical, uint[] colors, float[] positions,
        int brushStart = int.MinValue, int brushLength = 0)
    {
        if (width <= 0 || height <= 0) return;
        var span = vertical
            ? new GdiRect { X = x, Y = y - 1, Width = width, Height = height + 2 }
            : brushStart == int.MinValue
                ? new GdiRect { X = x - 1, Y = y, Width = width + 2, Height = height }
                : new GdiRect { X = brushStart, Y = y, Width = brushLength, Height = height };
        if (GdipCreateLineBrushFromRectI(ref span, colors[0], colors[^1], vertical ? 1 : 0, 3, out var brush) != 0) return;
        GdipSetLinePresetBlend(brush, colors, positions, colors.Length);
        GdipFillRectangleI(canvas, brush, x, y, width, height);
        GdipDeleteBrush(brush);
    }

    private static void Rounded(nint canvas, uint color, float x, float y, float width, float height, float radius)
    {
        var path = RoundedPath(x, y, width, height, radius);
        GdipCreateSolidFill(color, out var brush);
        GdipFillPath(canvas, brush, path);
        GdipDeleteBrush(brush);
        GdipDeletePath(path);
    }

    private static nint RoundedPath(float x, float y, float width, float height, float radius)
    {
        var diameter = Math.Min(radius * 2, Math.Min(width, height));
        GdipCreatePath(0, out var path);
        GdipAddPathArc(path, x, y, diameter, diameter, 180, 90);
        GdipAddPathArc(path, x + width - diameter, y, diameter, diameter, 270, 90);
        GdipAddPathArc(path, x + width - diameter, y + height - diameter, diameter, diameter, 0, 90);
        GdipAddPathArc(path, x, y + height - diameter, diameter, diameter, 90, 90);
        GdipClosePathFigure(path);
        return path;
    }

    private static void Text(nint canvas, string text, nint font, nint format, uint color, float x, float y, float width, float height)
    {
        if (font == 0 || text.Length == 0) return;
        GdipCreateSolidFill(color, out var brush);
        var area = new GdiRectF { X = x, Y = y, Width = width, Height = height };
        GdipDrawString(canvas, text, text.Length, font, ref area, format, brush);
        GdipDeleteBrush(brush);
    }

    // How far one of the block's rows has arrived, its cascade place counted from the first.
    private static float Arrival(float arrived, int row)
        => 1 - MathF.Pow(1 - Math.Clamp((arrived - row * CascadeGap) / ArriveSeconds, 0, 1), 3);

    // How far below its rest an arriving row still is, as a share of the rise; none when motion is turned down in Windows.
    private static float Lift(float shown) => _calm ? 0 : 1 - shown;

    private static float Smooth(float t) => t * t * (3 - 2 * t);

    private static uint Argb(uint rgb, float alpha) => (uint)Math.Round(Math.Clamp(alpha, 0, 1) * 255) << 24 | rgb & 0xFFFFFF;

    private static int U(float units) => (int)MathF.Round(units * _unit);

    private const int PremultipliedArgb = 0xE200B;

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        internal uint Version;
        internal nint DebugCallback;
        internal int SuppressBackgroundThread, SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)] private struct GdiRect { internal int X, Y, Width, Height; }
    [StructLayout(LayoutKind.Sequential)] private struct GdiRectF { internal float X, Y, Width, Height; }
    [StructLayout(LayoutKind.Sequential)] private struct Size { internal int Width, Height; }
    [StructLayout(LayoutKind.Sequential)] private struct BlendFunction { internal byte Operation, Flags, Alpha, Format; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, BitCount;
        internal uint Compression, ImageSize;
        internal int XPerMetre, YPerMetre;
        internal uint ColorsUsed, ColorsImportant, Palette;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LayeredInfo
    {
        internal uint Size;
        internal nint Target, Destination, WindowSize, Source, SourcePoint;
        internal uint Key;
        internal nint Blend;
        internal uint Flags;
        internal nint Dirty;
    }

    private delegate bool WindowVisitor(nint window, nint parameter);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void AnswerProcedure(nint window, uint message, nuint data, nint result);

    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, nint parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SendMessageCallback(nint window, uint message, nuint wParam, nint lParam, AnswerProcedure callback, nuint data);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, [Out] char[] name, int length);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Native.Point point);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Native.Message message, nint window, uint minimum, uint maximum, uint remove);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindowIndirect(nint window, ref LayeredInfo info);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint device);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint device);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint device, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint device);

    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(nint token);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipLoadImageFromFile(string path, out nint image);
    [DllImport("gdiplus.dll")] private static extern int GdipDisposeImage(nint image);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageWidth(nint image, out uint width);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageHeight(nint image, out uint height);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint scan0, out nint bitmap);
    [DllImport("gdiplus.dll")] private static extern int GdipGetImageGraphicsContext(nint image, out nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipGraphicsClear(nint graphics, uint color);
    [DllImport("gdiplus.dll")] private static extern int GdipFlush(nint graphics, int intention);
    [DllImport("gdiplus.dll")] private static extern int GdipSetSmoothingMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetInterpolationMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPixelOffsetMode(nint graphics, int mode);
    [DllImport("gdiplus.dll")] private static extern int GdipSetTextRenderingHint(nint graphics, int hint);
    [DllImport("gdiplus.dll")] private static extern int GdipSetClipRectI(nint graphics, int x, int y, int width, int height, int combine);
    [DllImport("gdiplus.dll")] private static extern int GdipResetClip(nint graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawImageRectRect(nint graphics, nint image, float x, float y, float width, float height, float sourceX, float sourceY, float sourceWidth, float sourceHeight, int unit, nint attributes, nint callback, nint data);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint color, out nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateLineBrushFromRectI(ref GdiRect area, uint from, uint to, int mode, int wrap, out nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipSetLinePresetBlend(nint brush, uint[] colors, float[] positions, int count);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateTexture(nint image, int wrap, out nint texture);
    [DllImport("gdiplus.dll")] private static extern int GdipTranslateTextureTransform(nint brush, float x, float y, int order);
    [DllImport("gdiplus.dll")] private static extern int GdipFillRectangleI(nint graphics, nint brush, int x, int y, int width, int height);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePen1(uint color, float width, int unit, out nint pen);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePen(nint pen);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePath(int fillMode, out nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathArc(nint path, float x, float y, float width, float height, float start, float sweep);
    [DllImport("gdiplus.dll")] private static extern int GdipClosePathFigure(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPath(nint graphics, nint brush, nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipDrawPath(nint graphics, nint pen, nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipDeletePath(nint path);
    [DllImport("gdiplus.dll")] private static extern int GdipAddPathEllipse(nint path, float x, float y, float width, float height);
    [DllImport("gdiplus.dll")] private static extern int GdipFillPolygon(nint graphics, nint brush, float[] points, int count, int fillMode);
    [DllImport("gdiplus.dll")] private static extern int GdipCreatePathGradientFromPath(nint path, out nint brush);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPathGradientCenterColor(nint brush, uint color);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPathGradientSurroundColorsWithCount(nint brush, uint[] colors, ref int count);
    [DllImport("gdiplus.dll")] private static extern int GdipSetPathGradientBlend(nint brush, float[] factors, float[] positions, int count);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipCreateFontFamilyFromName(string name, nint collection, out nint family);
    [DllImport("gdiplus.dll")] private static extern int GdipGetGenericFontFamilySansSerif(out nint family);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFontFamily(nint family);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFont(nint family, float size, int style, int unit, out nint font);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFont(nint font);
    [DllImport("gdiplus.dll")] private static extern int GdipStringFormatGetGenericTypographic(out nint format);
    [DllImport("gdiplus.dll")] private static extern int GdipCloneStringFormat(nint format, out nint clone);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteStringFormat(nint format);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatFlags(nint format, int flags);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatLineAlign(nint format, int align);
    [DllImport("gdiplus.dll")] private static extern int GdipSetStringFormatTrimming(nint format, int trimming);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(nint graphics, string text, int length, nint font, ref GdiRectF area, nint format, nint brush);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipMeasureString(nint graphics, string text, int length, nint font, ref GdiRectF area, nint format, out GdiRectF bounds, out int codepoints, out int lines);
}
