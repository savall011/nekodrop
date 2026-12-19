// SPDX-License-Identifier: GPL-2.0-only
namespace NekoDrop.Service;

/// <summary>
/// Intel: one daemon (nekodrop-radio.exe, iwxradio) for every family; the
/// family differences are the card's capabilities and --family.
/// </summary>
public sealed class IntelBackend : IVendorBackend
{
    public RadioVendor Vendor => RadioVendor.Intel;
    public string VendorId => "8086";
    public IReadOnlyList<IChipModule> Chips { get; } = [new IwxChip()];

    public IReadOnlyList<string> BuildArgs(IChipModule chip, RadioStart s)
    {
        var args = new List<string> { s.Channel.ToString(), "--width", s.Width.ToString() };
        if (!string.IsNullOrEmpty(s.Country)) args.AddRange(["--country", s.Country]);
        if (s.StaConf is not null) args.AddRange(["--sta-config", s.StaConf]);
        var caps = s.Profile.Capabilities;
        var supported = chip.Supported(s.Profile);
        if (caps.SupportsFastSend) args.AddRange(["--tx-window", "64"]);
        if (s.Aggregate && caps.SupportsAggregate) args.Add("--aggregate");
        if (s.FastUnlock && supported.HasFlag(RadioOptions.FastUnlock)) args.Add("--fast-unlock");
        if (s.CoexPlan && supported.HasFlag(RadioOptions.CoexPlan)) args.Add("--coex-plan");
        if (s.BtCoexBalanced) args.AddRange(["--bt-coex", "1"]);
        if (s.HighThroughput && supported.HasFlag(RadioOptions.HighThroughput)) args.Add("--he80");
        /* BE200 answers peers' receive ADDBA (#439 fixed the _staq / ADDBA stalls
         * that made the firmware's receive sessions unusable on the FM radio).
         * The BE211 runs the same Bz/MLD listener on the WH radio, so it takes the
         * same help: without it every peer's request is declined (status 37) and
         * uploads run one MPDU at a time (2026-12-12). */
        if (s.Profile.DeviceId == "272B" || CardCatalog.IsBe211(s.Profile)) args.Add("--bz-block-ack");
        args.AddRange(chip.ChipArgs(s));
        return args;
    }
}

/// <summary>Intel 22000 / AX210 / Bz families (iwxradio).</summary>
public sealed class IwxChip : IChipModule
{
    public ChipKind Kind => ChipKind.Iwx;
    public RadioVendor Vendor => RadioVendor.Intel;
    public string ExeName => "nekodrop-radio.exe";
    // IwxDevice::stop() resets the firmware and DMA; a hard kill leaves the card degraded.
    public ChipTraits Traits { get; } = new() { Stop = RadioStop.QuitCheckExit, EarlyFirmwareFault = true };

    /// <summary>The station options need Concurrent (the radio runs the station).
    /// --he80 is the 22000/AX210 listener's high-throughput mode; the Bz/MLD cards
    /// aggregate with --aggregate instead and keep their own listener layout.</summary>
    public RadioOptions Supported(AdapterProfile profile)
    {
        var caps = profile.Capabilities;
        var options = RadioOptions.None;
        if (caps.SupportsConcurrentWifi)
            options |= RadioOptions.FastUnlock | RadioOptions.CoexPlan | RadioOptions.DataPlaneAccel | RadioOptions.StationWifi6;
        /* --he80 is the 22000/AX210 listener's mode. The BE211 (E440, WH radio)
         * aggregates through --aggregate, but HE80 on that MLD listener is untested;
         * the VHT80 path is the one measured at 23.8 MB/s receiving and 24.6 MB/s
         * peak sending (18+ MB/s sustained), so it stays there. Every other card
         * keeps the options it shipped with. The BE200 takes the BE211's MLD
         * send path, so it stays off --he80 as well. */
        if (caps.SupportsAggregate && !CardCatalog.IsBe211(profile) && !CardCatalog.IsBe200(profile))
            options |= RadioOptions.HighThroughput;
        return options;
    }

    /// <summary>AX201 SoF/HR2 (docs/AX201-SOF.md): 5 GHz at 20 MHz, without HE80 (44 stalls at 80 MHz too, #478).</summary>
    public RadioStart Adapt(RadioStart s) =>
        s.Ax201SofNarrow149 && CardCatalog.IsAx201SofHr(s.Profile) && s.Channel > 14
            ? s with { Width = 20, HighThroughput = false, AwdlHe80Off = true }
            : s;

    /// <summary>--family when the model was chosen by hand (iwxradio/src/cards.h family_device).</summary>
    public IEnumerable<string> ChipArgs(RadioStart s) =>
        s.Profile.RadioFamily is { Length: > 0 } family ? ["--family", family] : [];
}
