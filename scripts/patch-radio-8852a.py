# Applies nekodrop's RTL8852AE (10EC:8852) bring-up to winawdl's devourer sources
# before they are built (upstream/devourer, the commit fetch-deps.ps1 pins).
# Usage: python patch-radio-8852a.py <winawdl folder>
#
# The RTL8852AE is the 8852A die (R_AX_SYS_CHIPINFO die-id 0x50), the one Kestrel
# die devourer leaves out: it drives the 8852B (0x51) and the 8852C (0x52).  The
# card is dispatched and identified here, and nothing more is claimed yet:
#
# - the PCI id 10EC:8852 selects the AX DMA plane with the 8852B register set
#   (Linux rtw89 gives the RTL8852AE and the RTL8852BE the same non-V1 BD ring
#   plane), where it used to fall through to the 88xx ring plane;
# - the die is a Kestrel variant of its own (C8852A) in the id table, so the
#   factory does not report an 8852A as a C8852B;
# - the device reads the die id and the cut version, as it does for every die,
#   and the radio refuses the bring-up before its first write: the 8852A power-on
#   sequence, firmware, init tables and PHY code are not ported, and neither are
#   the places where its DMA rings differ from the 8852B's.
#
# The 8852B / 8852C paths are untouched: every change sits behind the C8852A
# variant or the new PCI id.
#
# Idempotent; exits with an error when the source no longer matches.  Runs after
# patch-radio-c822.py, which also edits PcieTransport.cpp and WiFiDriver.cpp.
import pathlib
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
    print(rel + ': the RTL8852AE dispatch applied')


patch('src/kestrel/ChipVariant.h', [(
    'the variant enum',
    'enum class ChipVariant { C8852B, C8852C };',
    '/* nekodrop (RTL8852AE): the 8852A die (RTL8852AE, die-id 0x50) is a variant\n'
    ' * of its own. It is dispatched here and identified; its bring-up is not\n'
    ' * ported yet (scripts/patch-radio-8852a.py). */\n'
    'enum class ChipVariant { C8852A, C8852B, C8852C };',
)])

patch('src/kestrel/KestrelUsbIds.h', [(
    'the PCIe id table',
    '    {0x10ec, 0xb85b, ChipVariant::C8852B}, /* RTL8852BE (0xB85B variant) */',
    '    {0x10ec, 0xb85b, ChipVariant::C8852B}, /* RTL8852BE (0xB85B variant) */\n'
    '    {0x10ec, 0x8852, ChipVariant::C8852A}, /* nekodrop (RTL8852AE): RTL8852AE */',
)])

patch('src/kestrel/RtlKestrelDevice.h', [(
    'the die-id check',
    '    return (v == ChipVariant::C8852B && die_id == 0x51) ||\n'
    '           (v == ChipVariant::C8852C && die_id == 0x52);',
    '    /* nekodrop (RTL8852AE): 0x50 is the 8852A die. */\n'
    '    return (v == ChipVariant::C8852A && die_id == 0x50) ||\n'
    '           (v == ChipVariant::C8852B && die_id == 0x51) ||\n'
    '           (v == ChipVariant::C8852C && die_id == 0x52);',
)])

patch('src/kestrel/RtlKestrelDevice.cpp', [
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
     '/* nekodrop (RTL8852AE): the id-table name of a Kestrel die. */\n'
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
    ('the TX bring-up entry',
     '  if (!BringUpMonitor(channel)) {\n'
     '    _logger->error("Kestrel: TX bring-up failed");\n',
     '  /* nekodrop (RTL8852AE), bring-up step 1: the 8852A die is dispatched and\n'
     '   * the constructor has logged its die id and cut version, but nothing of\n'
     '   * its bring-up is ported (power-on, firmware, init tables, PHY code, and\n'
     '   * the DMA ring differences from the 8852B). Stop here, before the first\n'
     '   * bring-up write, so the card is left as the vendor driver had it and\n'
     '   * the service hands it back. */\n'
     '  if (_variant == kestrel::ChipVariant::C8852A) {\n'
     '    _logger->error("Kestrel: RTL8852AE (C8852A, die-id 0x50) is recognised, "\n'
     '                   "but its bring-up is not ported yet; stopping before the "\n'
     '                   "first bring-up write");\n'
     '    throw std::runtime_error(\n'
     '        "RTL8852AE (C8852A die) is recognised, but its bring-up is not "\n'
     '        "ported yet");\n'
     '  }\n'
     '  if (!BringUpMonitor(channel)) {\n'
     '    _logger->error("Kestrel: TX bring-up failed");\n'),
    ('the chip description',
     '  if (_variant == kestrel::ChipVariant::C8852C) {\n'
     '    c.chip_name = "RTL8852C";\n',
     '  if (_variant == kestrel::ChipVariant::C8852A) {\n'
     '    /* nekodrop (RTL8852AE) */\n'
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
    '    if (*kvariant == kestrel::ChipVariant::C8852A) {\n'
    '#if defined(DEVOURER_HAVE_KESTREL)\n'
    '      /* nekodrop (RTL8852AE): dispatched as its own die; RtlKestrelDevice\n'
    '       * reads the die id and refuses the bring-up until it is ported. */\n'
    '      _logger->info("Creating RtlKestrelDevice C8852A over PCIe ({}; PCI "\n'
    '                    "{:04x}:{:04x})",\n'
    '                    transport->bdf(), transport->pci_vendor_id(),\n'
    '                    transport->pci_device_id());\n'
    '      return std::make_unique<RtlKestrelDevice>(\n'
    '          RtlAdapter(std::move(transport), _logger, cfg), _logger,\n'
    '          kestrel::ChipVariant::C8852A, cfg);\n'
    '#else\n'
    '      _logger->error("RTL8852AE detected but Kestrel support is not compiled "\n'
    '                     "in (DEVOURER_KESTREL=OFF)");\n'
    '      return nullptr;\n'
    '#endif\n'
    '    }\n'
    '#if defined(DEVOURER_HAVE_KESTREL_8852B)\n',
)])

patch('src/PcieTransport.cpp', [
    ('the PCI device ids',
     'constexpr uint16_t kPciDidRtl8822ce = 0xC822;\n',
     'constexpr uint16_t kPciDidRtl8822ce = 0xC822;\n'
     'constexpr uint16_t kPciDidRtl8852ae = 0x8852; /* nekodrop (RTL8852AE) */\n'),
    ('the DMA plane selection',
     '  case kPciDidRtl8852be:\n'
     '  case kPciDidRtl8852beAlt:\n'
     '#if defined(DEVOURER_HAVE_KESTREL_8852B)\n',
     '  case kPciDidRtl8852ae:\n'
     '#if defined(DEVOURER_HAVE_KESTREL)\n'
     '    /* nekodrop (RTL8852AE): the 8852A die sits on the 8852B (non-V1) BD\n'
     '     * ring plane, as Linux rtw89 treats the RTL8852AE and RTL8852BE alike\n'
     '     * (one rtw89_pci_gen_ax pci_info). Without this case the id fell\n'
     '     * through to the 88xx ring plane below. The ring differences rtw89\n'
     '     * keeps between the two dies (BD RAM table, TX channel mask, the DMA\n'
     '     * stop and busy registers) are not ported; the factory stops the\n'
     '     * bring-up before any of them is exercised. */\n'
     '    _dma = std::make_unique<PcieDmaAx>(*this, _logger, _cfg.rx_poll_us,\n'
     '                                       _cfg.tx_quick_submit,\n'
     '                                       /*is_8852b=*/true);\n'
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
