// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AireCast.Core.Discovery;
using AireCast.Core.Mirror;
using AireCast.Core.Pairing;
using AireCast.Ui;

namespace AireCast.App;

/// <summary>Windows y Linux: la pantalla se captura y se codifica con FFmpeg.</summary>
internal sealed class DesktopPlatform : IMirrorPlatform
{
    public IReadOnlyList<string> Resolutions { get; } = VideoOptions.Resolutions.Keys.ToList();

    public string? ShareNote => null;

    public bool CanChooseEncoder => true;

    public IDisposable BeginDiscovery() => new NoLock();

    public Task<bool> CanExtendAsync() => ScreenCapture.CanExtendAsync();

    public IExtendSetup? ExtendSetup { get; } = OperatingSystem.IsWindows() ? new ParsecDriverSetup() : null;

    public Task MirrorAsync(AirPlayDevice device, Credentials? credentials, LiveMirror live, MirrorCallbacks callbacks, CancellationToken ct) =>
        MirrorController.RunAsync(device, credentials, live, ScreenCapture.Create, MirrorController.FindFfmpeg(), callbacks, ct: ct);

    private sealed class NoLock : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
