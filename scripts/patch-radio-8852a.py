# Applies nekodrop's RTL8852AE (10EC:8852) bring-up to winawdl's devourer sources
# before they are built (upstream/devourer, the commit fetch-deps.ps1 pins).
# Usage: python patch-radio-8852a.py <winawdl folder>
#
# The RTL8852AE is the 8852A die (R_AX_SYS_CHIPINFO die-id 0x50), the one Kestrel
# die devourer leaves out: it drives the 8852B (0x51) and the 8852C (0x52).  What
# this patch adds:
#
# - the PCI id 10EC:8852 is dispatched on the AX DMA plane's non-V1 register bank
#   (where it used to fall through to the 88xx plane), and the die is a Kestrel
#   variant of its own, C8852A, in the id table;
# - the transport knows the 8852A's PCIe layout: its thirteen TX channels (the
#   dual BD RAM table) and the second stop, busy and index-clear registers of
#   CH10 and CH11;
# - scripts/radio-8852a/Kestrel8852A.cpp is copied next to HalKestrel.cpp and
#   built.  It brings the die up as far as its firmware: chip version, MAC
#   power-on, download-phase DMA setup, PCIe pre-init, firmware download,
#   eFuse, MAC power-off.  Every step is ported from the Linux rtw89 driver
#   (v6.12), which drives this die;
# - the radio runs that bring-up for the 8852A in place of the 8852B's.  The MAC
#   and PHY initialisation that follows the firmware is not ported yet, so the
#   bring-up ends in a report and the radio refuses to start.
#
# The firmware is the Linux one, rtw89/rtw8852a_fw.bin from linux-firmware
# (fetched by scripts/fetch-deps.ps1); scripts/firmware-to-c.py turns it into
# hal/hal8852a_fw.c before this runs, as devourer carries its own images.
#
# The 8852B / 8852C paths are untouched: every change sits behind the C8852A
# variant or the new PCI id.
#
# Idempotent; exits with an error when the source no longer matches.  Runs after
# patch-radio-c822.py, which also edits PcieTransport.cpp and WiFiDriver.cpp.
import pathlib
import shutil
import sys

NL = chr(10)
root = pathlib.Path(sys.argv[1])
dev = root / 'upstream' / 'devourer'
MARK = 'nekodrop (RTL8852AE)'


def read(path):
    with open(path, encoding='utf-8', newline='') as f:
        text = f.read()
    eol = '\r\n' if '\r\n' in text else '\n'
    return text.replace('\r\n', '\n'), eol


def write(path, text, eol):
    with open(path, 'w', encoding='utf-8', newline='') as f:
        f.write(eol.join(text.split('\n')))


def patch(rel, hunks):
    """Applies (what, old, new) to one file; each old text must occur once."""
    path = dev / rel
    text, eol = read(path)
    if MARK in text:
        print(rel + ': already patched')
        return
    for what, old, new in hunks:
        if text.count(old) != 1:
            sys.exit('patch-radio-8852a.py: ' + rel + ': ' + what +
                     ' moved; the pinned commit changed, update this script')
        text = text.replace(old, new)
    write(path, text, eol)
    print(rel + ': the RTL8852AE changes applied')


def add_sources(name, text):
    """Copies scripts/radio-8852a/<name> into src/kestrel/ unless it is there."""
    src = pathlib.Path(__file__).resolve().parent / 'radio-8852a' / name
    dst = dev / 'src' / 'kestrel' / name
    current = dst.read_text(encoding='utf-8') if dst.exists() else None
    if current == src.read_text(encoding='utf-8'):
        print('src/kestrel/' + name + ': already in place')
        return
    shutil.copyfile(src, dst)
    print('src/kestrel/' + name + ': copied (' + text + ')')


# The firmware array must exist before CMake sees it in the source list.
for name in ('hal8852a_fw.c', 'hal8852a_fw.h'):
    if not (dev / 'hal' / name).exists():
        sys.exit('patch-radio-8852a.py: hal/' + name + ' is missing: the RTL8852AE '
                 'firmware was not turned into a C array (scripts/fetch-deps.ps1 '
                 'and scripts/firmware-to-c.py run before this in '
                 'scripts/build-radio-rtl.ps1)')

add_sources('Kestrel8852A.h', 'the header of the 8852A bring-up')
add_sources('Kestrel8852A.cpp', 'the 8852A bring-up as far as its firmware')

patch('CMakeLists.txt', [(
    'the devourer source list',
    '        src/kestrel/KestrelFwSched.cpp\n',
    '        src/kestrel/KestrelFwSched.cpp\n'
    '        # ' + MARK + ': the 8852A bring-up and its firmware image\n'
    '        src/kestrel/Kestrel8852A.cpp src/kestrel/Kestrel8852A.h\n'
    '        hal/hal8852a_fw.c hal/hal8852a_fw.h\n',
)])

patch('src/kestrel/ChipVariant.h', [(
    'the variant enum',
    'enum class ChipVariant { C8852B, C8852C };',
    '/* ' + MARK + ': the 8852A die (RTL8852AE, die-id 0x50) is a variant\n'
    ' * of its own, brought up by Kestrel8852A. */\n'
    'enum class ChipVariant { C8852A, C8852B, C8852C };',
)])

patch('src/kestrel/KestrelUsbIds.h', [(
    'the PCIe id table',
    '    {0x10ec, 0xb85b, ChipVariant::C8852B}, /* RTL8852BE (0xB85B variant) */',
    '    {0x10ec, 0xb85b, ChipVariant::C8852B}, /* RTL8852BE (0xB85B variant) */\n'
    '    {0x10ec, 0x8852, ChipVariant::C8852A}, /* ' + MARK + ': RTL8852AE */',
)])

patch('src/kestrel/HalKestrel.h', [(
    'the private helpers',
    'private:\n  /* Read-modify-write helpers on 32/16/8-bit registers. */\n',
    'private:\n'
    '  /* ' + MARK + ': the 8852A bring-up (Kestrel8852A) works through these\n'
    '   * helpers and the device. */\n'
    '  friend class Kestrel8852A;\n'
    '\n'
    '  /* Read-modify-write helpers on 32/16/8-bit registers. */\n',
)])

patch('src/kestrel/KestrelFw.h', [(
    'the firmware download helpers',
    '  bool poll_wcpu(uint32_t mask, uint32_t expect, const char *what);\n',
    '  /* ' + MARK + ': the 8852A firmware download sends its packets through\n'
    '   * this class. */\n'
    '  friend class Kestrel8852A;\n'
    '  bool poll_wcpu(uint32_t mask, uint32_t expect, const char *what);\n',
)])

patch('src/kestrel/KestrelFw.cpp', [(
    'the FWDL path poll budget',
    'bool KestrelFw::poll_wcpu(uint32_t mask, uint32_t expect, const char *what) {\n'
    '  for (uint32_t cnt = r::FWDL_WAIT_CNT; cnt != 0; --cnt) {\n',
    'bool KestrelFw::poll_wcpu(uint32_t mask, uint32_t expect, const char *what) {\n'
    '  /* ' + MARK + ': rtw89 gives fwdl_check_path_ready a 400 ms wall-clock\n'
    '   * budget (read_poll_timeout_atomic, 1 us x FWDL_WAIT_CNT). Here every\n'
    '   * rtw_read32 is a user-mode register-proxy round trip (~75 us), so\n'
    '   * FWDL_WAIT_CNT iterations took ~30 s on test v5 and ate the radio\n'
    '   * start-up timeout before download attempt 2 of 3 could run. */\n'
    '  for (uint32_t cnt = r::FWDL_WAIT_CNT / 100; cnt != 0; --cnt) {\n',
)])

patch('src/kestrel/HalKestrel.cpp', [
    ('the DMA idle poll',
     '  if (_variant != ChipVariant::C8852C) {\n'
     '    return idle(r::R_AX_PCIE_DMA_BUSY1, r::PCIE_DMA_BUSY1_CHANS_8852B,\n'
     '                "txdma ch") &&\n',
     '  if (_variant == ChipVariant::C8852A) {\n'
     '    /* ' + MARK + ': every TX channel of the 8852A is in use, and CH10 and\n'
     '     * CH11 report in a second register (rtw89 pci_info of the 8852A). */\n'
     '    return idle(r::R_AX_PCIE_DMA_BUSY1, 0x7FF00u, "txdma ch") &&\n'
     '           idle(0x131C, 0x3u, "txdma ch10/11") &&\n'
     '           idle(r::R_AX_PCIE_DMA_BUSY1, r::PCIE_DMA_BUSY1_RX, "rxdma");\n'
     '  }\n'
     '  if (_variant != ChipVariant::C8852C) {\n'
     '    return idle(r::R_AX_PCIE_DMA_BUSY1, r::PCIE_DMA_BUSY1_CHANS_8852B,\n'
     '                "txdma ch") &&\n'),
    ('the index clear',
     '  set32(r::R_AX_TXBD_RWPTR_CLR1, r::TXBD_RWPTR_CLR1_ALL);\n'
     '  if (_variant != ChipVariant::C8852C) {\n',
     '  set32(r::R_AX_TXBD_RWPTR_CLR1, r::TXBD_RWPTR_CLR1_ALL);\n'
     '  if (_variant == ChipVariant::C8852A) {\n'
     '    /* ' + MARK + ': CH10 and CH11 have their own clear register in the\n'
     '     * 8852A\'s register bank (R_AX_TXBD_RWPTR_CLR2). */\n'
     '    set32(0x1314, 0x3u);\n'
     '    set32(r::R_AX_RXBD_RWPTR_CLR, r::RXBD_RWPTR_CLR_ALL);\n'
     '    return;\n'
     '  }\n'
     '  if (_variant != ChipVariant::C8852C) {\n'),
    ('the TX channel stop',
     '  /* rtw89_pci_ctrl_txdma_ch_ax. */\n'
     '  if (_variant != ChipVariant::C8852C) {\n',
     '  /* rtw89_pci_ctrl_txdma_ch_ax. */\n'
     '  if (_variant == ChipVariant::C8852A) {\n'
     '    /* ' + MARK + ': every TX channel; CH10 and CH11 stop from a second\n'
     '     * register (R_AX_PCIE_DMA_STOP2). */\n'
     '    if (enable) {\n'
     '      clr32(r::R_AX_PCIE_DMA_STOP1, 0x7FF00u);\n'
     '      clr32(0x1310, 0x3u);\n'
     '    } else {\n'
     '      set32(r::R_AX_PCIE_DMA_STOP1, 0x7FF00u);\n'
     '      set32(0x1310, 0x3u);\n'
     '    }\n'
     '    return;\n'
     '  }\n'
     '  if (_variant != ChipVariant::C8852C) {\n'),
    ('the deinit',
     '   * off path itself requests an idle LTR, so a host-forbidden function is\n'
     '   * silenced instead. */\n'
     '  if (_device.ltr_allowed())\n',
     '   * off path itself requests an idle LTR, so a host-forbidden function is\n'
     '   * silenced instead. */\n'
     '  if (_variant == ChipVariant::C8852A) {\n'
     '    /* ' + MARK + ': rtw89_pci_ops_deinit asks for an idle LTR first on the\n'
     '     * 8852A, when the LTR block answers at all. */\n'
     '    const uint32_t ctrl0 = _device.rtw_read32(r::R_AX_LTR_CTRL_0);\n'
     '    if (!ltr_reg_unreadable(ctrl0))\n'
     '      _device.rtw_write32(r::R_AX_LTR_CTRL_0, ctrl0 | (1u << 4));\n'
     '  }\n'
     '  if (_device.ltr_allowed())\n'),
])

patch('src/PcieDmaAx.h', [
    ('the constructor',
     '            bool quick_submit = false, bool is_8852b = false);\n',
     '            bool quick_submit = false, bool is_8852b = false,\n'
     '            bool is_8852a = false);\n'),
    ('the active channels',
     '    return !_is_8852b || ch <= 3 || ch == 8 || ch == 9 || ch == 12;\n',
     '    return _is_8852a || !_is_8852b || ch <= 3 || ch == 8 || ch == 9 ||\n'
     '           ch == 12;\n'),
    ('the members',
     '  bool _is_8852b;\n',
     '  bool _is_8852b;\n'
     '  /* ' + MARK + ': the 8852A uses every TX channel */\n'
     '  bool _is_8852a;\n'),
])

patch('src/PcieDmaAx.cpp', [
    ('the constructor',
     'PcieDmaAx::PcieDmaAx(PcieTransport &t, Logger_t logger, int rx_poll_us,\n'
     '                     bool quick_submit, bool is_8852b)\n'
     '    : _t(t), _logger(std::move(logger)), _rx_poll_us(rx_poll_us),\n'
     '      _quick_submit(quick_submit), _is_8852b(is_8852b) {\n',
     'PcieDmaAx::PcieDmaAx(PcieTransport &t, Logger_t logger, int rx_poll_us,\n'
     '                     bool quick_submit, bool is_8852b, bool is_8852a)\n'
     '    : _t(t), _logger(std::move(logger)), _rx_poll_us(rx_poll_us),\n'
     '      _quick_submit(quick_submit), _is_8852b(is_8852b),\n'
     '      _is_8852a(is_8852a) {\n'),
    ('the close operations',
     '  if (_is_8852b) {\n'
     '    return {\n'
     '        {r::R_AX_PCIE_DMA_STOP1, r::B_AX_STOP_PCIEIO, true},\n',
     '  if (_is_8852a) {\n'
     '    /* ' + MARK + ': every TX channel, and CH10 and CH11 stop from the\n'
     '     * second register of the 8852A. */\n'
     '    return {\n'
     '        {r::R_AX_PCIE_DMA_STOP1, r::B_AX_STOP_PCIEIO, true},\n'
     '        {r::R_AX_PCIE_INIT_CFG1, r::B_AX_TXHCI_EN | r::B_AX_RXHCI_EN, false},\n'
     '        {r::R_AX_PCIE_DMA_STOP1, 0x7FF00u | r::B_AX_STOP_WPDMA, true},\n'
     '        {0x1310, 0x3u, true},\n'
     '    };\n'
     '  }\n'
     '  if (_is_8852b) {\n'
     '    return {\n'
     '        {r::R_AX_PCIE_DMA_STOP1, r::B_AX_STOP_PCIEIO, true},\n'),
    ('the channel table',
     '  const TxChRegs *ch_tbl = _is_8852b ? kTxCh8852B : kTxCh;\n',
     '  const TxChRegs *ch_tbl = _is_8852a ? kTxCh8852A\n'
     '                                  : (_is_8852b ? kTxCh8852B : kTxCh);\n'),
    ('the interrupt masks',
     'void PcieDmaAx::irq_mask() {\n'
     '  if (_is_8852b) {\n',
     'void PcieDmaAx::irq_mask() {\n'
     '  if (_is_8852b || _is_8852a) {\n'),
    ('the 8852B channel table',
     '    {0x1038, 0x1080, 0x1228, 0x1160, 28, 4, 1},  /* CH12 FWCMD */\n'
     '};\n',
     '    {0x1038, 0x1080, 0x1228, 0x1160, 28, 4, 1},  /* CH12 FWCMD */\n'
     '};\n'
     '/* ---- ' + MARK + ': the 8852A on the same register bank, with every channel\n'
     ' * and the dual BD RAM table (rtw89 rtw8852ae.c, pci.h, rtw89_bd_ram_table_dual). ---- */\n'
     'constexpr TxChRegs kTxCh8852A[PcieDmaAx::kTxChannels] = {\n'
     '    {0x1024, 0x1058, 0x1200, 0x1110, 0, 5, 2},    /* ACH0 */\n'
     '    {0x1026, 0x105C, 0x1204, 0x1118, 5, 5, 2},    /* ACH1 */\n'
     '    {0x1028, 0x1060, 0x1208, 0x1120, 10, 5, 2},   /* ACH2 */\n'
     '    {0x102A, 0x1064, 0x120C, 0x1128, 15, 5, 2},   /* ACH3 */\n'
     '    {0x102C, 0x1068, 0x1210, 0x1130, 20, 5, 2},   /* ACH4 */\n'
     '    {0x102E, 0x106C, 0x1214, 0x1138, 25, 5, 2},   /* ACH5 */\n'
     '    {0x1030, 0x1070, 0x1218, 0x1140, 30, 5, 2},   /* ACH6 */\n'
     '    {0x1032, 0x1074, 0x121C, 0x1148, 35, 5, 2},   /* ACH7 */\n'
     '    {0x1034, 0x1078, 0x1220, 0x1150, 40, 5, 1},   /* CH8  B0MG */\n'
     '    {0x1036, 0x107C, 0x1224, 0x1158, 45, 5, 1},   /* CH9  B0HI */\n'
     '    {0x1338, 0x137C, 0x1320, 0x1358, 50, 5, 1},   /* CH10 B1MG */\n'
     '    {0x133A, 0x1380, 0x1324, 0x1360, 55, 5, 1},   /* CH11 B1HI */\n'
     '    {0x1038, 0x1080, 0x1228, 0x1160, 60, 4, 1},   /* CH12 FWCMD */\n'
     '};\n'),
])

patch('src/kestrel/RtlKestrelDevice.cpp', [
    ('the includes',
     '#include "KestrelLe.h"\n'
     '#include "RadiotapBuilder.h"',
     '#include "KestrelLe.h"\n'
     '#include "Kestrel8852A.h" /* ' + MARK + ' */\n'
     '#include "RadiotapBuilder.h"'),
    ('the die names',
     '  case 0x54:\n'
     '    return "8851B";\n'
     '  default:\n'
     '    return "unknown";\n'
     '  }\n'
     '}\n',
     '  case 0x54:\n'
     '    return "8851B";\n'
     '  default:\n'
     '    return "unknown";\n'
     '  }\n'
     '}\n'
     '\n'
     '/* ' + MARK + ': the id-table name of a Kestrel die. */\n'
     'const char *variant_name(kestrel::ChipVariant variant) {\n'
     '  switch (variant) {\n'
     '  case kestrel::ChipVariant::C8852A:\n'
     '    return "8852A";\n'
     '  case kestrel::ChipVariant::C8852B:\n'
     '    return "8852B";\n'
     '  case kestrel::ChipVariant::C8852C:\n'
     '    return "8852C";\n'
     '  }\n'
     '  return "unknown";\n'
     '}\n'),
    ('the variant name in the die-id warning',
     '                  _variant == kestrel::ChipVariant::C8852B ? "8852B" : "8852C",\n',
     '                  variant_name(_variant),\n'),
    ('the RX bring-up entry',
     'bool RtlKestrelDevice::BringUpMonitor(SelectedChannel channel) {\n'
     '  _channel = channel;\n',
     'bool RtlKestrelDevice::BringUpMonitor(SelectedChannel channel) {\n'
     '  _channel = channel;\n'
     '  /* ' + MARK + ': the 8852A runs its own bring-up (see InitWrite). */\n'
     '  if (_variant == kestrel::ChipVariant::C8852A) {\n'
     '    std::string report;\n'
     '    kestrel::Kestrel8852A(_hal, _logger).run(report);\n'
     '    _logger->error("Kestrel: {}", report.c_str());\n'
     '    return false;\n'
     '  }\n'),
    ('the TX bring-up entry',
     '  if (!BringUpMonitor(channel)) {\n'
     '    _logger->error("Kestrel: TX bring-up failed");\n',
     '  /* ' + MARK + ': the 8852A die runs its own bring-up (Kestrel8852A),\n'
     '   * which powers the MAC on, downloads the firmware, reads the eFuse and\n'
     '   * powers the MAC off again. The MAC and PHY initialisation that follows\n'
     '   * the firmware is not ported yet, so the result is reported and the\n'
     '   * bring-up is refused here, before the 8852B\'s. */\n'
     '  if (_variant == kestrel::ChipVariant::C8852A) {\n'
     '    std::string report;\n'
     '    kestrel::Kestrel8852A(_hal, _logger).run(report);\n'
     '    _logger->error("Kestrel: {}", report.c_str());\n'
     '    throw std::runtime_error(report);\n'
     '  }\n'
     '  if (!BringUpMonitor(channel)) {\n'
     '    _logger->error("Kestrel: TX bring-up failed");\n'),
    ('the chip description',
     '  if (_variant == kestrel::ChipVariant::C8852C) {\n'
     '    c.chip_name = "RTL8852C";\n',
     '  if (_variant == kestrel::ChipVariant::C8852A) {\n'
     '    /* ' + MARK + ' */\n'
     '    c.chip_name = "RTL8852A";\n'
     '    c.marketing_names = "RTL8852AE";\n'
     '    c.chip_id = 0x50; /* R_AX_SYS_CHIPINFO die-id */\n'
     '    c.variant = "C8852A";\n'
     '  } else if (_variant == kestrel::ChipVariant::C8852C) {\n'
     '    c.chip_name = "RTL8852C";\n'),
])

patch('src/WiFiDriver.cpp', [(
    'the PCIe factory',
    '#endif\n'
    '    }\n'
    '#if defined(DEVOURER_HAVE_KESTREL_8852B)\n',
    '#endif\n'
    '    }\n'
    '  if (*kvariant == kestrel::ChipVariant::C8852A) {\n'
    '#if defined(DEVOURER_HAVE_KESTREL)\n'
    '    /* ' + MARK + ': dispatched as its own die; RtlKestrelDevice runs the\n'
    '     * 8852A bring-up (Kestrel8852A). */\n'
    '    _logger->info("Creating RtlKestrelDevice C8852A over PCIe ({}; PCI "\n'
    '                  "{:04x}:{:04x})",\n'
    '                  transport->bdf(), transport->pci_vendor_id(),\n'
    '                  transport->pci_device_id());\n'
    '    return std::make_unique<RtlKestrelDevice>(\n'
    '        RtlAdapter(std::move(transport), _logger, cfg), _logger,\n'
    '        kestrel::ChipVariant::C8852A, cfg);\n'
    '#else\n'
    '    _logger->error("RTL8852AE detected but Kestrel support is not compiled "\n'
    '                   "in (DEVOURER_KESTREL=OFF)");\n'
    '    return nullptr;\n'
    '#endif\n'
    '  }\n'
    '#if defined(DEVOURER_HAVE_KESTREL_8852B)\n',
)])

patch('src/PcieTransport.cpp', [
    ('the PCI device ids',
     'constexpr uint16_t kPciDidRtl8822ce = 0xC822;\n',
     'constexpr uint16_t kPciDidRtl8822ce = 0xC822;\n'
     'constexpr uint16_t kPciDidRtl8852ae = 0x8852; /* ' + MARK + ' */\n'),
    ('the DMA plane selection',
     '  case kPciDidRtl8852be:\n'
     '  case kPciDidRtl8852beAlt:\n'
     '#if defined(DEVOURER_HAVE_KESTREL_8852B)\n',
     '  case kPciDidRtl8852ae:\n'
     '#if defined(DEVOURER_HAVE_KESTREL)\n'
     '    /* ' + MARK + ': the 8852A die sits on the 8852B (non-V1) BD ring\n'
     '     * plane, as Linux rtw89 gives the RTL8852AE and the RTL8852BE one\n'
     '     * rtw89_pci_gen_ax. Without this case the id fell through to the\n'
     '     * 88xx ring plane below. The plane is told it is an 8852A: every TX\n'
     '     * channel and the dual BD RAM table. */\n'
     '    _dma = std::make_unique<PcieDmaAx>(*this, _logger, _cfg.rx_poll_us,\n'
     '                                       _cfg.tx_quick_submit,\n'
     '                                       /*is_8852b=*/true,\n'
     '                                       /*is_8852a=*/true);\n'
     '    return true;\n'
     '#else\n'
     '    _logger->error("PcieTransport: RTL8852AE ({:04x}:{:04x}) needs "\n'
     '                   "DEVOURER_KESTREL=ON",\n'
     '                   _pci_vid, _pci_did);\n'
     '    return false;\n'
     '#endif\n'
     '  case kPciDidRtl8852be:\n'
     '  case kPciDidRtl8852beAlt:\n'
     '#if defined(DEVOURER_HAVE_KESTREL_8852B)\n'),
])
