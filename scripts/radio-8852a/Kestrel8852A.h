// SPDX-License-Identifier: GPL-2.0-only
/* RTL8852AE (the 8852A die of the Kestrel family) brought as far as its
 * firmware, for nekodrop's RTL radio (nekodrop-radio-rtl.exe).
 *
 * devourer drives the 8852B and the 8852C dies. The 8852A differs from the
 * 8852B in its power sequences, the download-phase buffer layout, the PCIe
 * channel table, the firmware image and the layout of that image's header, so
 * it gets a bring-up of its own here instead of the 8852B path in HalKestrel
 * and KestrelFw. The steps are ported from the Linux rtw89 driver
 * (drivers/net/wireless/realtek/rtw89, v6.12): rtw8852a.c and rtw8852ae.c for
 * the die, mac.c, pci.c, fw.c and efuse.c for the steps. rtw89 is
 * SPDX-License-Identifier: GPL-2.0 OR BSD-3-Clause,
 * Copyright(c) 2019-2021 Realtek Corporation.
 *
 * scripts/patch-radio-8852a.py copies this file next to HalKestrel.cpp before
 * the radio is built. What runs, in the order of rtw89's first initialisation
 * of the chip (rtw89_chip_efuse_info_setup):
 *
 *   1. the chip version, which also selects the firmware image;
 *   2. the MAC power-on sequence of the 8852A;
 *   3. the download-phase DMA setup (host interface, buffer layout, flow
 *      control);
 *   4. the PCIe pre-init, with the thirteen TX channels of the 8852A;
 *   5. the firmware download and the wait for the firmware to be ready;
 *   6. the physical eFuse, logged for the port of the MAC and PHY;
 *   7. the MAC power-off sequence of the 8852A.
 *
 * The MAC and PHY initialisation that follows the firmware is not ported yet,
 * so the radio stops here and reports how far it got. */

#ifndef KESTREL_KESTREL_8852A_H
#define KESTREL_KESTREL_8852A_H

#include <cstdint>
#include <string>
#include <utility>

#include "HalKestrel.h"
#include "logger.h"

namespace kestrel {

class Kestrel8852A {
public:
  Kestrel8852A(HalKestrel &hal, Logger_t logger)
      : _hal{hal}, _logger{std::move(logger)} {}

  /* Runs steps 1 to 7. Whenever step 2 powered the MAC on, step 7 powers it
   * off again before this returns, whatever happened in between. Returns true
   * when the firmware booted (steps 1 to 5); `report` gets the one-line
   * result for the radio's bring-up message. */
  bool run(std::string &report);

  /* Chip version as rtw89 numbers it: 0 CAV, 1 CBV, 2 CCV. */
  uint8_t chip_version() const { return _cv; }

private:
  bool identify();
  bool power_on();
  bool dmac_pre_init();
  bool pcie_pre_init();
  bool download_firmware();
  bool dump_efuse();
  void power_off();

  /* The WCPU off and on around a download attempt, the 8852A way. */
  void disable_cpu();
  bool enable_cpu();
  void mem_write(uint32_t offset, uint32_t value);
  uint32_t mem_read(uint32_t offset);

  /* MDIO access to the PCIe PHY: one read/write cycle on the Gen1 or the Gen2
   * PHY, and a masked clear built from two of them. */
  bool mdio_start(uint8_t addr, bool gen2, uint16_t flag);
  bool mdio_clr(uint8_t addr, uint16_t mask, bool gen2);

  HalKestrel &_hal;
  Logger_t _logger;
  uint8_t _cv = 0;
  bool _powered = false;
  bool _fw_booted = false;
  const uint8_t *_fw = nullptr; /* the selected image in the firmware blob */
  uint32_t _fw_len = 0;
};

} /* namespace kestrel */

#endif /* KESTREL_KESTREL_8852A_H */
