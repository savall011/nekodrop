// SPDX-License-Identifier: GPL-2.0-only
/* The RTL8852AE (8852A die) brought as far as its firmware; see Kestrel8852A.h
 * for what runs and where it comes from. */

#include "Kestrel8852A.h"

#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <utility>
#include <vector>

#include "KestrelFw.h"
#include "KestrelLe.h"
#include "MacRegAx.h"
#include "PreciseDelay.h"
#include "hal8852a_fw.h" /* the firmware image, generated at build time */

namespace kestrel {

namespace {
namespace r = kestrel::reg;

void delay_us(uint32_t us) { devourer::precise_delay_us(us); }

/* Registers and bits of the 8852A that MacRegAx.h does not carry. The names in
 * the comments are rtw89's (reg.h, pci.h, efuse.c), and so are the values. */
constexpr uint16_t kSysCfg1 = 0x00F0;       /* R_AX_SYS_CFG1 */
constexpr uint16_t kSysChipInfo = 0x00FC;   /* R_AX_SYS_CHIPINFO */
constexpr uint16_t kGpio07FuncSel = 0x02D0; /* R_AX_GPIO0_7_FUNC_SEL */
constexpr uint16_t kScoreboard = 0x00AC;    /* R_AX_SCOREBOARD */
constexpr uint8_t kNotifyTpMajor = 0x81;    /* MAC_AX_NOTIFY_TP_MAJOR */
constexpr uint8_t kNotifyPwrMajor = 0x80;   /* MAC_AX_NOTIFY_PWR_MAJOR */
constexpr uint16_t kUdm2 = 0x01F8;          /* R_AX_UDM2 */
/* CPU-local memory, reached through the filter-model window
 * (rtw89_mac_mem_write with RTW89_MAC_MEM_CPU_LOCAL). */
constexpr uint32_t kCpuLocalBase = 0x18003000;
constexpr uint32_t kWdtCtrl = 0x0040;   /* R_AX_WDT_CTRL */
constexpr uint32_t kWdtStatus = 0x0044; /* R_AX_WDT_STATUS */
constexpr uint32_t kB_AX_FsWdtInt = 1u << 8;
constexpr uint32_t kB_AX_FsWdtIntMsk = 1u << 0;
/* The DLE clock enables live in R_AX_DMAC_CLK_EN. */
constexpr uint32_t kB_AX_DleWdeClkEn = 1u << 26;
constexpr uint32_t kB_AX_DlePleClkEn = 1u << 23;
/* eFuse: R_AX_EFUSE_CTRL_1, B_AX_EF_CELL_SEL_MASK; R_AX_SYS_WL_EFUSE_CTRL,
 * B_AX_AUTOLOAD_SUS. */
constexpr uint16_t kEfuseCtrl1 = 0x0038;
constexpr uint32_t kB_AX_EfCellSelMsk = 3u << 8;
constexpr uint16_t kSysWlEfuseCtrl = 0x000A;
constexpr uint16_t kB_AX_AutoloadSus = 1u << 5;
constexpr uint32_t kEfusePhysicalSize = 1216; /* physical_efuse_size */
constexpr uint32_t kEfuseLogicalSize = 1536;  /* logical_efuse_size */
constexpr uint32_t kEfuseSecCtrlSize = 4;     /* sec_ctrl_efuse_size */
/* PCIe: R_AX_PCIE_DMA_STOP2, R_AX_PCIE_DMA_BUSY2 and R_AX_TXBD_RWPTR_CLR2 of
 * the 8852A's register bank; B_AX_DIS_RXDMA_PRE in R_AX_PCIE_INIT_CFG1;
 * B_AX_EN_CHKDSC_NO_RX_STUCK in R_AX_PCIE_EXP_CTRL; the PHY registers
 * RAC_ANA24 (B_AX_DEGLITCH) and RAC_ANA26 (B_AX_RXEN) over MDIO. */
constexpr uint16_t kPcieDmaStop2 = 0x1310;
constexpr uint16_t kTxbdRwptrClr2 = 0x1314;
constexpr uint32_t kB_AX_DisRxdmaPre = 1u << 2;
constexpr uint32_t kB_AX_EnChkdscNoRxStuck = 1u << 20;
constexpr uint8_t kRacAna24 = 0x24;
constexpr uint16_t kB_AX_Deglitch = 0x0F00;
constexpr uint8_t kRacAna26 = 0x26;
constexpr uint16_t kB_AX_Rxen = 0xC000;
/* The 8852A's WDE is 4096 unlinked 64-byte pages in the download layout
 * (rtw89_mac_size.wde_size4), so the PLE region starts at
 * 4096 * 64 / DLE_BOUND_UNIT (8 KiB). */
constexpr uint32_t kDlfwPleStartBound = 4096 * 64 / 8192;
/* WDE pages held for the WCPU queue while the firmware downloads
 * (rtw89_mac_dle_init takes the minimum from the normal layout, wde_qt7). */
constexpr uint32_t kDlfwWdeWcpuMin = 48;
constexpr uint32_t kFwdlAttempts = 3; /* FWDL_TRY_CNT_MIPS in KestrelFw */
constexpr uint8_t kFwTypeNormal = 1;  /* RTW89_FW_NORMAL */
constexpr uint8_t kFwSecuritySection = 9; /* FWDL_SECURITY_SECTION_TYPE */

/* One step of a power sequence (rtw89_pwr_cfg) on the MAC register byte
 * `addr`: either a read-modify-write of the bits in `mask`, or a wait until
 * those bits read `val`. `cv` holds the chip versions the step is for, one bit
 * each. */
struct PwrStep {
  uint16_t addr;
  uint8_t mask;
  uint8_t val;
  uint8_t cv;
  bool poll;
};
constexpr uint8_t kCvAll = 0xFF; /* PWR_CV_MSK_ALL */
constexpr uint8_t kCvCav = 0x01; /* PWR_CV_MSK_A: chip version 0 */
constexpr uint8_t kCvCbv = 0x02; /* PWR_CV_MSK_B: chip version 1 */

/* rtw8852a_pwron without its USB and SDIO steps. */
constexpr PwrStep kPwrOn[] = {
    {0x00C6, 0x40, 0x40, kCvCbv, false},
    {0x0005, 0x18, 0x00, kCvAll, false},
    {0x0005, 0x80, 0x00, kCvAll, false},
    {0x0005, 0x04, 0x00, kCvAll, false},
    {0x0006, 0x02, 0x02, kCvAll, true},
    {0x0006, 0x01, 0x01, kCvAll, false},
    {0x0005, 0x01, 0x01, kCvAll, false},
    {0x0005, 0x01, 0x00, kCvAll, true},
    /* rtw8852a_pwron toggles B_AX_PLATFORM_EN at 0x0088 five times as
     * 1/0/1/0/1, but this is a warm card repeatedly taken from and handed
     * back to Windows' driver, not a cold probe: test v6 proved the pulse
     * leaves the MAC platform in reset here (WDE_INI_STATUS stays 0, [3/7]
     * fails), while plain writes let DLE init and the firmware sections
     * start. The WCPU bootrom reset is done later by disable_cpu()'s own
     * B_AX_PLATFORM_EN pulse, exactly as rtw89_mac_disable_cpu_ax does. */
    {0x0088, 0x01, 0x01, kCvAll, false},
    {0x0088, 0x01, 0x01, kCvAll, false},
    {0x0088, 0x01, 0x01, kCvAll, false},
    {0x0088, 0x01, 0x01, kCvAll, false},
    {0x0088, 0x01, 0x01, kCvAll, false},
    {0x0083, 0x40, 0x00, kCvAll, false},
    {0x0080, 0x20, 0x20, kCvAll, false},
    {0x0024, 0x1F, 0x00, kCvAll, false},
    {0x02A0, 0x02, 0x02, kCvAll, false},
    {0x02A2, 0xE0, 0x00, kCvAll, false},
    {0x0071, 0x10, 0x00, kCvAll, false}, /* PWR_INTF_MSK_PCIE */
    {0x0010, 0x04, 0x04, kCvCav, false}, /* PCIe, chip version 0 only */
    {0x02A0, 0xC0, 0x00, kCvCav, false}, /* chip version 0 only */
    {0xFFFF, 0x00, 0x00, kCvAll, false},
};

/* rtw8852a_pwroff without its USB and SDIO steps. */
constexpr PwrStep kPwrOff[] = {
    {0x02F0, 0xFF, 0x00, kCvAll, false},
    {0x02F1, 0xFF, 0x00, kCvAll, false},
    {0x0006, 0x01, 0x01, kCvAll, false},
    {0x0002, 0x03, 0x00, kCvAll, false},
    {0x0082, 0x03, 0x00, kCvAll, false},
    {0x0005, 0x02, 0x02, kCvAll, false},
    {0x0005, 0x02, 0x00, kCvAll, true},
    {0x0091, 0x01, 0x00, kCvAll, false}, /* PWR_INTF_MSK_PCIE */
    {0x0092, 0x10, 0x10, kCvAll, false}, /* PWR_INTF_MSK_PCIE */
    {0x0005, 0x04, 0x04, kCvAll, false}, /* PWR_INTF_MSK_PCIE */
    {0xFFFF, 0x00, 0x00, kCvAll, false},
};

/* rtw89_mac_pwr_seq for chip version `cv`: 8-bit register accesses, and a poll
 * of 1000 us x PWR_POLL_CNT per waiting step. */
bool pwr_seq(RtlAdapter &d, Logger_t logger, uint8_t cv,
             const PwrStep *steps) {
  const uint8_t cv_bit = static_cast<uint8_t>(1u << cv);
  for (const PwrStep *s = steps; s->addr != 0xFFFF; ++s) {
    if ((s->cv & cv_bit) == 0)
      continue;
    if (s->poll) {
      uint8_t v = 0;
      uint32_t i = 0;
      for (; i < r::PWR_POLL_CNT; i++) {
        v = d.rtw_read8(s->addr);
        if ((v & s->mask) == (s->val & s->mask))
          break;
        delay_us(r::PWR_POLL_DLY_US);
      }
      if (i == r::PWR_POLL_CNT) {
        logger->error("Kestrel 8852A: power sequence: byte 0x{:04x} still "
                      "0x{:02x} after {} ms (mask 0x{:02x}, wanted 0x{:02x})",
                      s->addr, v, r::PWR_POLL_CNT / 1000, s->mask, s->val);
        return false;
      }
    } else {
      const uint8_t v = static_cast<uint8_t>(
          (d.rtw_read8(s->addr) & static_cast<uint8_t>(~s->mask)) |
          (s->val & s->mask));
      d.rtw_write8(s->addr, v);
    }
  }
  return true;
}

/* The logical eFuse map of the 8852A (struct rtw8852a_efuse in rtw8852a.h);
 * offsetof gives the field positions, as it does in rtw89. */
struct TssiOffset8852A {
  uint8_t cck_tssi[6];        /* TSSI_CCK_CH_GROUP_NUM */
  uint8_t bw40_tssi[5];       /* TSSI_MCS_2G_CH_GROUP_NUM */
  uint8_t rsvd[7];
  uint8_t bw40_1s_tssi_5g[14]; /* TSSI_MCS_5G_CH_GROUP_NUM */
};
#pragma pack(push, 1)
struct EfuseMap8852A {
  uint8_t rsvd[0x210];
  TssiOffset8852A path_a_tssi;
  uint8_t rsvd1[10];
  TssiOffset8852A path_b_tssi;
  uint8_t rsvd2[94];
  uint8_t channel_plan;
  uint8_t xtal_k;
  uint8_t rsvd3;
  uint8_t iqk_lck;
  uint8_t rsvd4[5];
  uint8_t rfe_options;  /* reg_setting, tx/rx diversity, ac mode, module type */
  uint8_t rsvd5;
  uint8_t coex_options; /* shared antenna, coex type, antenna isolation */
  uint8_t eeprom_version;
  uint8_t customer_id;
  uint8_t tx_bb_swing_2g;
  uint8_t tx_bb_swing_5g;
  uint8_t tx_cali_pwr_trk_mode;
  uint8_t trx_path_selection;
  uint8_t rfe_type;
  uint8_t country_code[2];
};
#pragma pack(pop)

/* One log line of `n` bytes from `data` in hex, at most 32. */
std::string hex_line(const uint8_t *data, uint32_t n) {
  char line[8 + 32 * 3 + 1];
  int used = 0;
  for (uint32_t i = 0; i < n && i < 32; i++)
    used += std::snprintf(line + used, sizeof(line) - static_cast<size_t>(used),
                          "%02x ", data[i]);
  return used > 0 ? std::string(line, static_cast<size_t>(used - 1))
                  : std::string();
}

const char *version_name(uint8_t cv) {
  static const char *const kNames[] = {"CAV", "CBV", "CCV"};
  return cv < 3 ? kNames[cv] : "unknown";
}

} /* namespace */

bool Kestrel8852A::identify() {
  RtlAdapter &d = _hal._device;
  const uint32_t die = d.rtw_read8(kSysChipInfo);
  const uint32_t cfg1 = d.rtw_read32(kSysCfg1);
  const uint32_t field = (cfg1 >> 12) & 0xF; /* B_AX_CHIP_VER_MASK */
  const uint32_t gpio = d.rtw_read32(kGpio07FuncSel);
  /* rtw89_read_chip_ver (core.c): on an 8852A the version field does not tell
   * the first two versions apart; CBV is the first cut that maps the GPIO
   * register, so a dead-bus read there (RTW89_R32_DEAD, mac.h: 0xDEADBEEF)
   * means CAV. */
  _cv = field <= 1 ? static_cast<uint8_t>(gpio == 0xDEADBEEFu ? 0 : 1)
                   : static_cast<uint8_t>(field);
  _logger->info("Kestrel 8852A [1/7] die-id 0x{:02x}; SYS_CFG1=0x{:08x} "
                "(version field {}), GPIO0_7_FUNC_SEL=0x{:08x}: chip version "
                "{} ({})",
                die, cfg1, field, gpio, _cv, version_name(_cv));

  /* rtw89_mfw_recognize: the firmware file is a container of images, each for
   * a chip version; take the newest one for this version or an earlier one. */
  const uint8_t *blob = reinterpret_cast<const uint8_t *>(array_8852a_fw);
  const uint32_t blob_len = array_8852a_fw_len;
  if (blob_len < 16 || blob[0] != 0xFF) {
    _logger->error("Kestrel 8852A: the firmware image is not a multi-firmware "
                   "container ({} bytes, signature 0x{:02x})",
                   blob_len, blob_len > 0 ? blob[0] : 0);
    return false;
  }
  uint32_t best_cv = 0;
  for (uint32_t i = 0; i < blob[1]; i++) {
    const size_t e = static_cast<size_t>(16 + i * 16);
    if (e + 16 > blob_len)
      break;
    const uint8_t cv = blob[e];
    const uint8_t type = blob[e + 1];
    const uint8_t mp = blob[e + 2];
    const uint32_t shift = le32(blob + e + 4);
    const uint32_t size = le32(blob + e + 8);
    if (type != kFwTypeNormal || mp != 0 || cv > _cv)
      continue;
    if (shift > blob_len || size > blob_len - shift)
      continue;
    if (_fw == nullptr || best_cv < cv) {
      _fw = blob + shift;
      _fw_len = size;
      best_cv = cv;
    }
  }
  if (_fw == nullptr) {
    _logger->error("Kestrel 8852A: no firmware image for chip version {} "
                   "({}); the container holds {} images",
                   _cv, version_name(_cv), blob[1]);
    return false;
  }
  const uint32_t w1 = le32(_fw + 4);
  _logger->info("Kestrel 8852A: firmware {}.{}.{}.{} for chip version {} "
                "({} bytes)",
                w1 & 0xFF, (w1 >> 8) & 0xFF, (w1 >> 16) & 0xFF, w1 >> 24,
                best_cv, _fw_len);
  return true;
}

bool Kestrel8852A::power_on() {
  RtlAdapter &d = _hal._device;
  /* rtw89_mac_power_switch(on): a MAC found on is switched off first. */
  const uint32_t state =
      (d.rtw_read32(r::R_AX_IC_PWR_STATE) >> r::B_AX_WLMAC_PWR_STE_SH) &
      r::B_AX_WLMAC_PWR_STE_MSK;
  if (state == 1) {
    _logger->info("Kestrel 8852A [2/7] the MAC is already on; switching it "
                  "off first");
    power_off();
  }
  if (!pwr_seq(d, _logger, _cv, kPwrOn)) {
    _logger->warn("Kestrel 8852A [2/7] the power-on sequence did not finish; "
                  "trying once more after a power-off");
    power_off();
    if (!pwr_seq(d, _logger, _cv, kPwrOn)) {
      _logger->error("Kestrel 8852A [2/7] MAC power-on failed "
                     "(IC_PWR_STATE=0x{:08x})",
                     d.rtw_read32(r::R_AX_IC_PWR_STATE));
      return false;
    }
  }
  _powered = true;
  /* rtw89_mac_power_switch(on) ends by telling the firmware the major
   * power state through the scoreboard. */
  d.rtw_write8(static_cast<uint16_t>(kScoreboard + 3), kNotifyTpMajor);
  _logger->info("Kestrel 8852A [2/7] MAC powered on (IC_PWR_STATE=0x{:08x})",
                d.rtw_read32(r::R_AX_IC_PWR_STATE));
  return true;
}

void Kestrel8852A::power_off() {
  RtlAdapter &d = _hal._device;
  const bool ok = pwr_seq(d, _logger, _cv, kPwrOff);
  d.rtw_write8(static_cast<uint16_t>(kScoreboard + 3), kNotifyPwrMajor);
  _powered = false;
  if (ok)
    _logger->info("Kestrel 8852A [7/7] MAC powered off "
                  "(IC_PWR_STATE=0x{:08x})",
                  d.rtw_read32(r::R_AX_IC_PWR_STATE));
  else
    _logger->error("Kestrel 8852A [7/7] the MAC power-off sequence did not "
                   "finish (IC_PWR_STATE=0x{:08x})",
                   d.rtw_read32(r::R_AX_IC_PWR_STATE));
}

bool Kestrel8852A::dmac_pre_init() {
  RtlAdapter &d = _hal._device;
  /* rtw89_mac_ctrl_hci_dma_trx(on), then rtw89_mac_dmac_pre_init for a die
   * that is not the 8852C. */
  _hal.set32(r::R_AX_HCI_FUNC_EN, r::B_AX_HCI_TXDMA_EN | r::B_AX_HCI_RXDMA_EN);
  d.rtw_write32(r::R_AX_DMAC_FUNC_EN, r::B_AX_MAC_FUNC_EN |
                                          r::B_AX_DMAC_FUNC_EN |
                                          r::B_AX_DISPATCHER_EN |
                                          r::B_AX_PKT_BUF_EN);
  d.rtw_write32(r::R_AX_DMAC_CLK_EN, r::B_AX_DISPATCHER_CLK_EN);

  /* rtw89_mac_dle_init(QTA_DLFW) with the 8852A's buffer layout. */
  _hal.clr32(r::R_AX_DMAC_FUNC_EN, r::B_AX_DLE_WDE_EN | r::B_AX_DLE_PLE_EN);
  _hal.set32(r::R_AX_DMAC_CLK_EN, kB_AX_DleWdeClkEn | kB_AX_DlePleClkEn);
  /* WDE: 64-byte pages, no linked pages (wde_size4 has 4096 unlinked ones). */
  _hal.field32(r::R_AX_WDE_PKTBUF_CFG, r::S_AX_WDE_PAGE_SEL_64,
               r::B_AX_WDE_PAGE_SEL_MSK, r::B_AX_WDE_PAGE_SEL_SH);
  _hal.field32(r::R_AX_WDE_PKTBUF_CFG, 0, r::B_AX_WDE_START_BOUND_MSK,
               r::B_AX_WDE_START_BOUND_SH);
  _hal.field32(r::R_AX_WDE_PKTBUF_CFG, 0, r::B_AX_WDE_FREE_PAGE_NUM_MSK,
               r::B_AX_WDE_FREE_PAGE_NUM_SH);
  /* PLE: 128-byte pages starting after the WDE, 64 linked pages
   * (ple_size4). */
  _hal.field32(r::R_AX_PLE_PKTBUF_CFG, r::S_AX_PLE_PAGE_SEL_128,
               r::B_AX_PLE_PAGE_SEL_MSK, r::B_AX_PLE_PAGE_SEL_SH);
  _hal.field32(r::R_AX_PLE_PKTBUF_CFG, kDlfwPleStartBound,
               r::B_AX_PLE_START_BOUND_MSK, r::B_AX_PLE_START_BOUND_SH);
  _hal.field32(r::R_AX_PLE_PKTBUF_CFG, 64, r::B_AX_PLE_FREE_PAGE_NUM_MSK,
               r::B_AX_PLE_FREE_PAGE_NUM_SH);
  auto qta = [&](uint16_t reg, uint32_t mn, uint32_t mx) {
    d.rtw_write32(reg, ((mn & r::QTA_SIZE_MSK) << r::QTA_MIN_SH) |
                           ((mx & r::QTA_SIZE_MSK) << r::QTA_MAX_SH));
  };
  /* WDE quota: nothing reserved except the pages the WCPU queue keeps from
   * the normal layout. */
  qta(r::R_AX_WDE_QTA0_CFG, 0, 0);
  qta(r::R_AX_WDE_QTA1_CFG, kDlfwWdeWcpuMin, 0);
  qta(r::R_AX_WDE_QTA3_CFG, 0, 0);
  qta(r::R_AX_WDE_QTA4_CFG, 0, 0);
  /* PLE quota (ple_qt13): 16 pages for C2H, 48 for H2C, nothing else. */
  for (uint16_t reg = r::R_AX_PLE_QTA0_CFG; reg <= r::R_AX_PLE_QTA10_CFG;
       reg += 4) {
    if (reg == r::R_AX_PLE_QTA2_CFG)
      qta(reg, 16, 16);
    else if (reg == r::R_AX_PLE_QTA3_CFG)
      qta(reg, 48, 48);
    else
      qta(reg, 0, 0);
  }
  _hal.set32(r::R_AX_DMAC_FUNC_EN, r::B_AX_DLE_WDE_EN | r::B_AX_DLE_PLE_EN);
  if (!_hal.chk_dle_rdy(r::R_AX_WDE_INI_STATUS,
                        r::B_AX_WDE_Q_MGN_INI_RDY |
                            r::B_AX_WDE_BUF_MGN_INI_RDY, "WDE") ||
      !_hal.chk_dle_rdy(r::R_AX_PLE_INI_STATUS,
                        r::B_AX_PLE_Q_MGN_INI_RDY |
                            r::B_AX_PLE_BUF_MGN_INI_RDY, "PLE"))
    return false;

  /* rtw89_mac_hfc_init(reset, en = off, h2c_en = on): the firmware command
   * channel alone, with the PCIe reservation of hfc_preccfg_pcie. */
  _hal.clr32(r::R_AX_HCI_FC_CTRL, r::B_AX_HCI_FC_EN | r::B_AX_HCI_FC_CH12_EN);
  d.rtw_write32(r::R_AX_CH_PAGE_CTRL,
                static_cast<uint32_t>(r::HFC_PCIE_H2C_PREC &
                                      r::B_AX_PREC_PAGE_CH12_MSK)
                    << r::B_AX_PREC_PAGE_CH12_SH);
  _hal.field32(r::R_AX_HCI_FC_CTRL, r::HFC_FULL_COND_X1,
               r::B_AX_HCI_FC_CH12_FULL_COND_MSK,
               r::B_AX_HCI_FC_CH12_FULL_COND_SH);
  _hal.clr32(r::R_AX_HCI_FC_CTRL, r::B_AX_HCI_FC_EN);
  _hal.set32(r::R_AX_HCI_FC_CTRL, r::B_AX_HCI_FC_CH12_EN);
  _logger->info("Kestrel 8852A [3/7] download-phase DMA setup done "
                "(DMAC_FUNC_EN=0x{:08x}, WDE_INI_STATUS=0x{:08x}, "
                "PLE_INI_STATUS=0x{:08x})",
                d.rtw_read32(r::R_AX_DMAC_FUNC_EN),
                d.rtw_read32(r::R_AX_WDE_INI_STATUS),
                d.rtw_read32(r::R_AX_PLE_INI_STATUS));
  return true;
}

bool Kestrel8852A::mdio_start(uint8_t addr, bool gen2, uint16_t flag) {
  RtlAdapter &d = _hal._device;
  d.rtw_write8(r::R_AX_MDIO_CFG, static_cast<uint8_t>(addr & 0x1F));
  uint16_t cfg = d.rtw_read16(r::R_AX_MDIO_CFG);
  /* MDIO_PG0_G1 and MDIO_PG1_G1 address the Gen1 PHY; MDIO_PG0_G2 and
   * MDIO_PG1_G2 the Gen2 one. */
  const uint32_t page = gen2 ? (addr < 0x20 ? 2u : 3u) : (addr < 0x20 ? 0u : 1u);
  cfg = static_cast<uint16_t>(r::set_clr_word(cfg, page,
                                              r::B_AX_MDIO_PHY_ADDR_MSK,
                                              r::B_AX_MDIO_PHY_ADDR_SH));
  d.rtw_write16(r::R_AX_MDIO_CFG, cfg);
  d.rtw_write16(r::R_AX_MDIO_CFG, static_cast<uint16_t>(cfg | flag));
  for (uint32_t i = 0; i < 200; i++) { /* 10 us x 200: rtw89's 2 ms window */
    if ((d.rtw_read16(r::R_AX_MDIO_CFG) & flag) == 0)
      return true;
    delay_us(10);
  }
  return false;
}

bool Kestrel8852A::mdio_clr(uint8_t addr, uint16_t mask, bool gen2) {
  RtlAdapter &d = _hal._device;
  if (!mdio_start(addr, gen2, static_cast<uint16_t>(r::B_AX_MDIO_RFLAG))) {
    _logger->error("Kestrel 8852A: MDIO read of 0x{:02x} on the Gen{} PHY "
                   "did not finish",
                   addr, gen2 ? 2 : 1);
    return false;
  }
  d.rtw_write16(r::R_AX_MDIO_WDATA,
                static_cast<uint16_t>(d.rtw_read16(r::R_AX_MDIO_RDATA) &
                                      static_cast<uint16_t>(~mask)));
  if (!mdio_start(addr, gen2, static_cast<uint16_t>(r::B_AX_MDIO_WFLAG))) {
    _logger->error("Kestrel 8852A: MDIO write to 0x{:02x} on the Gen{} PHY "
                   "did not finish",
                   addr, gen2 ? 2 : 1);
    return false;
  }
  return true;
}

bool Kestrel8852A::pcie_pre_init() {
  RtlAdapter &d = _hal._device;
  /* The host's rule first, as on the 8852B: a function the host forbids LTR
   * for must never send one. */
  if (!d.ltr_allowed())
    _hal.pcie_ltr_silence();

  /* rtw89_pci_ops_mac_pre_init_ax, the steps of the 8852A. */
  _hal.set32(r::R_AX_PCIE_INIT_CFG1, kB_AX_DisRxdmaPre); /* rxdma_prefth */
  _hal.clr32(r::R_AX_PCIE_PS_CTRL, r::B_AX_L1OFF_PWR_OFF_EN); /* l1off_pwroff */
  /* deglitch_setting: clear B_AX_DEGLITCH on both PHY generations. */
  if (!mdio_clr(kRacAna24, kB_AX_Deglitch, false) ||
      !mdio_clr(kRacAna24, kB_AX_Deglitch, true))
    return false;
  /* l2_rxen_lat: clear B_AX_RXEN on both PHY generations. */
  if (!mdio_clr(kRacAna26, kB_AX_Rxen, false) ||
      !mdio_clr(kRacAna26, kB_AX_Rxen, true))
    return false;
  _hal.clr32(r::R_AX_SYS_PW_CTRL, r::B_AX_PSUS_OFF_CAPC_EN); /* aphy_pwrcut */
  _hal.set32(r::R_AX_SYS_SDIO_CTRL, r::B_AX_PCIE_DIS_L2_CTRL_LDO_HCI);
  _hal.clr32(r::R_AX_SYS_SDIO_CTRL, r::B_AX_PCIE_DIS_WLSUS_AFT_PDN); /* hci_ldo */
  _hal.set32(r::R_AX_HCI_OPT_CTRL, r::B_AX_WAKE_CTRL); /* power_wake */
  _hal.clr32(r::R_AX_PCIE_EXP_CTRL, r::B_AX_SIC_EN_FORCE_CLKREQ); /* set_sic */
  { /* set_lbc: the 2 ms link-bad-check timer, its flag and enable. */
    uint32_t lbc = d.rtw_read32(r::R_AX_LBC_WATCHDOG);
    lbc = r::set_clr_word(lbc, r::MAC_AX_LBC_TMR_2MS, r::B_AX_LBC_TIMER_MSK,
                          r::B_AX_LBC_TIMER_SH);
    lbc |= r::B_AX_LBC_FLAG | r::B_AX_LBC_EN;
    d.rtw_write32(r::R_AX_LBC_WATCHDOG, lbc);
  }
  /* set_dbg, with the 8852A's descriptor-check enable. */
  _hal.set32(r::R_AX_PCIE_DBG_CTRL,
             r::B_AX_ASFF_FULL_NO_STK | r::B_AX_EN_STUCK_DBG);
  _hal.set32(r::R_AX_PCIE_EXP_CTRL, kB_AX_EnChkdscNoRxStuck);
  /* set_keep_reg */
  _hal.set32(r::R_AX_PCIE_INIT_CFG1,
             r::B_AX_PCIE_TXRST_KEEP_REG | r::B_AX_PCIE_RXRST_KEEP_REG);

  /* Stop the DMA, program the rings with the 8852A's thirteen TX channels,
   * and reopen only the firmware command channel. */
  _hal.set32(r::R_AX_PCIE_DMA_STOP1, r::B_AX_STOP_WPDMA);
  _hal.pcie_ctrl_dma_all(false);
  if (!_hal.pcie_poll_dma_idle())
    return false;
  _hal.pcie_clr_idx_all();
  _hal.pcie_mode_op();
  d.hci_setup();
  if (!_hal.pcie_rst_bdram())
    return false;
  _hal.pcie_ctrl_txdma_ch(false);
  _hal.clr32(r::R_AX_PCIE_DMA_STOP1, r::B_AX_STOP_CH12);
  _hal.pcie_ctrl_dma_all(true);
  _logger->info("Kestrel 8852A [4/7] PCIe pre-init done (DMA up, the "
                "firmware command channel open)");
  return true;
}

void Kestrel8852A::mem_write(uint32_t offset, uint32_t value) {
  RtlAdapter &d = _hal._device;
  /* rtw89_mac_mem_write: the CPU-local window is FILTER_MODEL_ADDR plus the
   * wide R_AX_INDIR_ACCESS_ENTRY (0x40000), exactly as KestrelFw's
   * fwdl_patch_fw_delay uses it. 0x0C00 is R_AX_SEC_CTRL, not the
   * indirect-access entry: the old port wrote the watchdog-disabled value
   * into the secure-boot control register instead. */
  d.rtw_write32(r::R_AX_FILTER_MODEL_ADDR, kCpuLocalBase + offset);
  d.rtw_write32_wide(r::R_AX_INDIR_ACCESS_ENTRY, value);
}

uint32_t Kestrel8852A::mem_read(uint32_t offset) {
  RtlAdapter &d = _hal._device;
  d.rtw_write32(r::R_AX_FILTER_MODEL_ADDR, kCpuLocalBase + offset);
  return d.rtw_read32_wide(r::R_AX_INDIR_ACCESS_ENTRY);
}

void Kestrel8852A::disable_cpu() {
  RtlAdapter &d = _hal._device;
  /* rtw89_mac_disable_cpu_ax. */
  _hal.clr32(r::R_AX_PLATFORM_ENABLE, r::B_AX_WCPU_EN);
  _hal.clr32(r::R_AX_WCPU_FW_CTRL,
             r::B_AX_WCPU_FWDL_EN | r::B_AX_H2C_PATH_RDY | r::B_AX_FWDL_PATH_RDY);
  _hal.clr32(r::R_AX_SYS_CLK_CTRL, r::B_AX_CPU_CLK_EN);
  /* rtw89_disable_fw_watchdog on a die that is not an 885xB: the watchdog is
   * stopped through the CPU-local memory, not by an APB-wrap reset. */
  mem_write(kWdtCtrl, 0); /* WDT_CTRL_ALL_DIS */
  uint32_t status = mem_read(kWdtStatus);
  status |= kB_AX_FsWdtInt;
  status &= ~kB_AX_FsWdtIntMsk;
  mem_write(kWdtStatus, status);
  _hal.clr32(r::R_AX_PLATFORM_ENABLE, r::B_AX_PLATFORM_EN);
  _hal.set32(r::R_AX_PLATFORM_ENABLE, r::B_AX_PLATFORM_EN);
}

bool Kestrel8852A::enable_cpu() {
  RtlAdapter &d = _hal._device;
  /* rtw89_mac_enable_cpu_ax(boot reason power-on, download, no BB). */
  if (d.rtw_read32(r::R_AX_PLATFORM_ENABLE) & r::B_AX_WCPU_EN) {
    _logger->error("Kestrel 8852A: the WCPU is still enabled");
    return false;
  }
  d.rtw_write32(r::R_AX_UDM1, 0);
  d.rtw_write32(kUdm2, 0);
  d.rtw_write32(r::R_AX_HALT_H2C_CTRL, 0);
  d.rtw_write32(r::R_AX_HALT_C2H_CTRL, 0);
  d.rtw_write32(r::R_AX_HALT_H2C, 0);
  d.rtw_write32(r::R_AX_HALT_C2H, 0);
  _hal.set32(r::R_AX_SYS_CLK_CTRL, r::B_AX_CPU_CLK_EN);
  uint32_t v = d.rtw_read32(r::R_AX_WCPU_FW_CTRL);
  v &= ~(r::B_AX_WCPU_FWDL_EN | r::B_AX_H2C_PATH_RDY | r::B_AX_FWDL_PATH_RDY);
  v = r::set_clr_word(v, r::FWDL_INITIAL_STATE, r::B_AX_WCPU_FWDL_STS_MSK,
                      r::B_AX_WCPU_FWDL_STS_SH);
  v |= r::B_AX_WCPU_FWDL_EN;
  d.rtw_write32(r::R_AX_WCPU_FW_CTRL, v);
  uint16_t reason = d.rtw_read16(r::R_AX_BOOT_REASON);
  reason = static_cast<uint16_t>(r::set_clr_word(reason, r::AX_BOOT_REASON_PWR_ON,
                                                  r::B_AX_BOOT_REASON_MSK,
                                                  r::B_AX_BOOT_REASON_SH));
  d.rtw_write16(r::R_AX_BOOT_REASON, reason);
  _hal.set32(r::R_AX_PLATFORM_ENABLE, r::B_AX_WCPU_EN);
  _logger->info("Kestrel 8852A [5/7] WCPU released "
                "(PLATFORM_ENABLE=0x{:08x}, SYS_CLK_CTRL=0x{:08x}, "
                "WCPU_FW_CTRL=0x{:08x}, BOOT_DBG=0x{:08x})",
                d.rtw_read32(r::R_AX_PLATFORM_ENABLE),
                d.rtw_read32(r::R_AX_SYS_CLK_CTRL),
                d.rtw_read32(r::R_AX_WCPU_FW_CTRL),
                d.rtw_read32(r::R_AX_BOOT_DBG));
  return true;
}

bool Kestrel8852A::download_firmware() {
  KestrelFw &fw = _hal._fw;
  RtlAdapter &d = _hal._device;

  /* rtw89_fw_hdr_parser_v0: the header every 8852A image starts with. */
  struct Section {
    uint32_t len;
    uint32_t offset; /* in the image */
  };
  std::vector<Section> sections;
  uint32_t hdr_len = 0;
  if (_fw_len < 32) {
    _logger->error("Kestrel 8852A: the firmware image is too short ({} bytes)",
                   _fw_len);
    return false;
  }
  const uint32_t sec_num = (le32(_fw + 24) >> 8) & 0xFF; /* w6 */
  const bool dynamic = ((le32(_fw + 28) >> 16) & 0x1) != 0; /* w7 */
  const uint32_t base_hdr_len = 32 + sec_num * 16;
  hdr_len = dynamic ? (le32(_fw + 12) >> 16) & 0xFF /* w3 */ : base_hdr_len;
  if (sec_num == 0 || hdr_len < base_hdr_len || hdr_len > _fw_len ||
      (dynamic && le32(_fw + base_hdr_len) != hdr_len - base_hdr_len)) {
    _logger->error("Kestrel 8852A: cannot read the firmware header ({} "
                   "sections, {} bytes, image {} bytes)",
                   sec_num, hdr_len, _fw_len);
    return false;
  }
  uint32_t image_end = hdr_len;
  uint32_t trailing = 0; /* signatures after the sections; not downloaded */
  for (uint32_t i = 0; i < sec_num; i++) {
    const uint8_t *sh = _fw + 32 + i * 16;
    const uint32_t w1 = le32(sh + 4);
    uint32_t len = w1 & 0xFFFFFF;
    if ((w1 & (1u << 28)) != 0)
      len += r::FWDL_SECTION_CHKSUM_LEN;
    if (((w1 >> 24) & 0xF) == kFwSecuritySection)
      trailing += le32(sh + 8) * r::FWDL_SECURITY_SIGLEN;
    sections.push_back({len, image_end});
    _logger->info("Kestrel 8852A [5/7] firmware section {}: type {} at "
                  "0x{:08x}, {} bytes",
                  i, (w1 >> 24) & 0xF, le32(sh) & 0x1FFFFFFF, len);
    image_end += len;
  }
  if (image_end > _fw_len || _fw_len - image_end != trailing) {
    _logger->error("Kestrel 8852A: the firmware sections end at {} of {} "
                   "bytes ({} signature bytes)",
                   image_end, _fw_len, trailing);
    return false;
  }
  /* rtw89_fw_download_tweak_hdr_v0: the header names the packet size the
   * boot ROM expects, and the download sends packets of
   * FWDL_SECTION_PER_PKT_LEN. */
  std::vector<uint8_t> header(_fw, _fw + hdr_len);
  put_le32(header.data() + 28,
           (le32(header.data() + 28) & ~0xFFFFu) | r::FWDL_SECTION_PER_PKT_LEN);

  for (uint32_t attempt = 1; attempt <= kFwdlAttempts; attempt++) {
    disable_cpu();
    if (!enable_cpu())
      return false;
    /* rtw89_fw_download_suit: wait for the H2C path, send the header, wait
     * for the download path, send every section in packets. */
    bool sent =
        fw.poll_wcpu(r::B_AX_H2C_PATH_RDY, r::B_AX_H2C_PATH_RDY,
                     "8852A H2C path ready") &&
        fw.send_fwdl_packet(header.data(), hdr_len, /*is_header=*/true, 0) &&
        fw.poll_wcpu(r::B_AX_FWDL_PATH_RDY, r::B_AX_FWDL_PATH_RDY,
                     "8852A download path ready");
    if (sent) {
      d.rtw_write32(r::R_AX_HALT_H2C_CTRL, 0);
      d.rtw_write32(r::R_AX_HALT_C2H_CTRL, 0);
      const uint32_t fw_total = image_end - hdr_len;
      uint32_t sent_total = 0, logged_at = 0;
      for (const Section &s : sections) {
        for (uint32_t done = 0; sent && done < s.len;) {
          const uint32_t packet = s.len - done < r::FWDL_SECTION_PER_PKT_LEN
                                      ? s.len - done
                                      : r::FWDL_SECTION_PER_PKT_LEN;
          sent = fw.send_fwdl_packet(_fw + s.offset + done, packet,
                                     /*is_header=*/false, 0);
          done += packet;
          sent_total += packet;
          if (sent && sent_total - logged_at >= 32768) {
            logged_at = sent_total;
            _logger->info("Kestrel 8852A [5/7] firmware download at {} of "
                          "{} bytes",
                          sent_total, fw_total);
          }
        }
      }
    }
    if (sent) {
      delay_us(5000); /* the mdelay(5) before rtw89_fw_check_rdy */
      if (fw.check_fw_rdy()) {
        _fw_booted = true;
        _logger->info("Kestrel 8852A [5/7] firmware booted (attempt {})",
                      attempt);
        return true;
      }
    }
    _logger->warn("Kestrel 8852A [5/7] download attempt {} of {} failed "
                  "(WCPU_FW_CTRL=0x{:08x}, BOOT_DBG=0x{:08x}, "
                  "HALT_C2H_CTRL=0x{:08x}, HALT_C2H=0x{:08x})",
                  attempt, kFwdlAttempts, d.rtw_read32(r::R_AX_WCPU_FW_CTRL),
                  d.rtw_read32(r::R_AX_BOOT_DBG),
                  d.rtw_read32(r::R_AX_HALT_C2H_CTRL),
                  d.rtw_read32(r::R_AX_HALT_C2H));
  }
  return false;
}

bool Kestrel8852A::dump_efuse() {
  RtlAdapter &d = _hal._device;
  const bool autoload =
      (d.rtw_read16(kSysWlEfuseCtrl) & kB_AX_AutoloadSus) != 0;
  /* rtw89_switch_efuse_bank(to the WLAN bank), a step of the 8852A. */
  uint32_t cell = d.rtw_read32(kEfuseCtrl1) & kB_AX_EfCellSelMsk;
  if (cell != 0) {
    d.rtw_write32(kEfuseCtrl1, d.rtw_read32(kEfuseCtrl1) & ~kB_AX_EfCellSelMsk);
    cell = d.rtw_read32(kEfuseCtrl1) & kB_AX_EfCellSelMsk;
    if (cell != 0) {
      _logger->error("Kestrel 8852A [6/7] the eFuse bank stayed at {} "
                     "(EFUSE_CTRL_1=0x{:08x})",
                     cell >> 8, d.rtw_read32(kEfuseCtrl1));
      return false;
    }
  }
  /* rtw89_dump_physical_efuse_map_ddv. The 8852A takes no eFuse power-cut
   * step around the reads. */
  std::vector<uint8_t> physical(kEfusePhysicalSize, 0xFF);
  for (uint32_t addr = 0; addr < kEfusePhysicalSize; addr++) {
    d.rtw_write32(r::R_AX_EFUSE_CTRL,
                  (addr & r::B_AX_EF_ADDR_MSK) << r::B_AX_EF_ADDR_SH);
    uint32_t value = 0;
    uint32_t i = 0;
    for (; i < r::EFUSE_WAIT_CNT_PLUS; i++) {
      value = d.rtw_read32(r::R_AX_EFUSE_CTRL);
      if ((value & r::B_AX_EF_RDY) != 0)
        break;
      delay_us(1);
    }
    if (i == r::EFUSE_WAIT_CNT_PLUS) {
      _logger->error("Kestrel 8852A [6/7] eFuse byte 0x{:03x} did not become "
                     "ready (EFUSE_CTRL=0x{:08x})",
                     addr, value);
      return false;
    }
    physical[addr] = static_cast<uint8_t>(value & 0xFF);
  }
  /* rtw89_dump_logical_efuse_map: physical headers name a block of the
   * logical map and which of its four 16-bit words follow. */
  std::vector<uint8_t> logical(kEfuseLogicalSize, 0xFF);
  uint32_t phys = kEfuseSecCtrlSize;
  while (phys + 1 < kEfusePhysicalSize - kEfuseSecCtrlSize) {
    const uint8_t hdr1 = physical[phys], hdr2 = physical[phys + 1];
    if (hdr1 == 0xFF || hdr2 == 0xFF)
      break;
    const uint32_t block = ((hdr2 & 0xF0) >> 4) | ((hdr1 & 0x0F) << 4);
    const uint8_t words = hdr2 & 0x0F;
    phys += 2;
    for (uint32_t word = 0; word < 4; word++) {
      if ((words & (1u << word)) != 0)
        continue;
      const uint32_t at = block * 8 + word * 2;
      if (phys + 1 >= kEfusePhysicalSize - kEfuseSecCtrlSize ||
          at + 1 >= kEfuseLogicalSize) {
        _logger->error("Kestrel 8852A [6/7] eFuse header at 0x{:03x} points "
                       "past the map",
                       phys - 2);
        return false;
      }
      logical[at] = physical[phys];
      logical[at + 1] = physical[phys + 1];
      phys += 2;
    }
  }
  /* The first bytes of the map hold the station address, which is not
   * logged. */
  const EfuseMap8852A *map = reinterpret_cast<const EfuseMap8852A *>(logical.data());
  _logger->info("Kestrel 8852A [6/7] eFuse read (autoload {}): rfe_type {}, "
                "xtal_k {}, trx_path_selection {}, channel_plan {}, customer "
                "id {}, eeprom version {}",
                autoload ? "ok" : "not reported", map->rfe_type, map->xtal_k,
                map->trx_path_selection, map->channel_plan, map->customer_id,
                map->eeprom_version);
  for (uint32_t at = 0; at < kEfusePhysicalSize; at += 32) {
    uint8_t line[32];
    for (uint32_t i = 0; i < 32 && at + i < kEfusePhysicalSize; i++)
      line[i] = static_cast<uint8_t>((at + i >= 2 && at + i < 16)
                                         ? 0
                                         : physical[at + i]);
    _logger->info("Kestrel 8852A: eFuse {:03x}: {}", at, hex_line(line, 32));
  }
  return true;
}

bool Kestrel8852A::run(std::string &report) {
  const char *stage = "reading the chip version";
  bool ok = identify();
  if (ok) {
    stage = "the MAC power-on";
    ok = power_on();
  }
  if (ok) {
    stage = "the download-phase DMA setup";
    ok = dmac_pre_init();
  }
  if (ok) {
    stage = "the PCIe pre-init";
    ok = pcie_pre_init();
  }
  if (ok) {
    stage = "the firmware download";
    ok = download_firmware();
  }
  const bool efuse_ok = ok && dump_efuse();
  /* Step 7, whatever happened above, whenever the MAC was powered on. */
  if (_powered)
    power_off();

  char tail[192];
  int used = 0;
  if (!ok && _fw == nullptr) {
    used = std::snprintf(tail, sizeof(tail),
                         ": stopped at %s: the firmware set holds no image for "
                         "this chip version",
                         stage);
  } else if (!ok) {
    used = std::snprintf(tail, sizeof(tail), ": stopped at %s", stage);
  } else {
    const uint32_t version = le32(_fw + 4);
    used = std::snprintf(tail, sizeof(tail),
                         ": firmware %u.%u.%u.%u booted, eFuse %s; the MAC and "
                         "PHY initialisation is not ported yet",
                         version & 0xFF, (version >> 8) & 0xFF,
                         (version >> 16) & 0xFF, version >> 24,
                         efuse_ok ? "read" : "not read");
  }
  if (used < 0)
    used = 0;
  if (static_cast<size_t>(used) >= sizeof(tail))
    used = static_cast<int>(sizeof(tail)) - 1;
  report = "RTL8852AE (8852A, chip version " + std::to_string(_cv) +
           std::string(tail, static_cast<size_t>(used));
  return ok;
}

} /* namespace kestrel */
