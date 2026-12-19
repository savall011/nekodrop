// SPDX-License-Identifier: GPL-2.0-only
//! On-demand AirDrop BLE wake watcher (`app/NekoDrop.Core/Networking/Wake.cs`).
//!
//! Listens passively for Apple company ID `0x004C` advertisements whose first byte is
//! type `0x05` (AirDrop sheet open), debounced at 15 seconds.

use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

const APPLE_COMPANY_ID: u16 = 0x004C;
const AIRDROP_ADV_TYPE: u8 = 0x05;
const DEBOUNCE: Duration = Duration::from_secs(15);

/// Active Apple BLE wake watcher handle; stops automatically on drop.
pub struct WakeHandle {
    #[cfg(windows)]
    watcher: Option<windows::Devices::Bluetooth::Advertisement::BluetoothLEAdvertisementWatcher>,
    started: bool,
}

impl WakeHandle {
    pub fn is_started(&self) -> bool {
        self.started
    }

    pub fn stop(&mut self) {
        #[cfg(windows)]
        if let Some(w) = self.watcher.take() {
            let _ = w.Stop();
        }
        self.started = false;
    }
}

impl Drop for WakeHandle {
    fn drop(&mut self) {
        self.stop();
    }
}

/// Starts a passive WinRT `BluetoothLEAdvertisementWatcher` listening for Apple
/// `0x004C` type `0x05` advertisements and invoking `on_nearby()` (15s debounce).
#[cfg(windows)]
pub fn start_apple_wake_watcher<F>(on_nearby: F) -> WakeHandle
where
    F: Fn() + Send + Sync + 'static,
{
    use crate::ble::winrt_util::{buffer_from_bytes, bytes_from_buffer, ensure_mta};
    use windows::Devices::Bluetooth::Advertisement::{
        BluetoothLEAdvertisementFilter, BluetoothLEAdvertisementReceivedEventArgs,
        BluetoothLEAdvertisementWatcher, BluetoothLEManufacturerData, BluetoothLEScanningMode,
    };
    use windows::Foundation::TypedEventHandler;

    ensure_mta();
    let cb = Arc::new(on_nearby);
    let last_hit = Arc::new(Mutex::new(None::<Instant>));

    let try_start = || -> windows::core::Result<BluetoothLEAdvertisementWatcher> {
        let watcher = BluetoothLEAdvertisementWatcher::new()?;
        watcher.SetScanningMode(BluetoothLEScanningMode::Passive)?;

        if let Ok(filter) = BluetoothLEAdvertisementFilter::new() {
            if let (Ok(adv), Ok(buf)) = (filter.Advertisement(), buffer_from_bytes(&[AIRDROP_ADV_TYPE]))
            {
                if let (Ok(list), Ok(mfg)) = (
                    adv.ManufacturerData(),
                    BluetoothLEManufacturerData::Create(APPLE_COMPANY_ID, &buf),
                ) {
                    let _ = list.Append(&mfg);
                    let _ = watcher.SetAdvertisementFilter(&filter);
                }
            }
        }

        let cb_inner = cb.clone();
        let last_inner = last_hit.clone();
        watcher.Received(&TypedEventHandler::<
            BluetoothLEAdvertisementWatcher,
            BluetoothLEAdvertisementReceivedEventArgs,
        >::new(move |_, args| {
            let Some(args) = args else { return Ok(()) };
            let Ok(adv) = args.Advertisement() else {
                return Ok(());
            };
            let Ok(mfgs) = adv.ManufacturerData() else {
                return Ok(());
            };
            for m in mfgs {
                if m.CompanyId().ok() != Some(APPLE_COMPANY_ID) {
                    continue;
                }
                let Ok(data) = m.Data() else { continue };
                let Ok(bytes) = bytes_from_buffer(&data) else {
                    continue;
                };
                if bytes.first().copied() != Some(AIRDROP_ADV_TYPE) {
                    continue;
                }
                let now = Instant::now();
                let mut guard = last_inner.lock().unwrap();
                if guard.is_some_and(|prev| now.saturating_duration_since(prev) < DEBOUNCE) {
                    return Ok(());
                }
                *guard = Some(now);
                drop(guard);
                cb_inner();
                return Ok(());
            }
            Ok(())
        }))?;

        watcher.Start()?;
        Ok(watcher)
    };

    match try_start() {
        Ok(w) => WakeHandle {
            watcher: Some(w),
            started: true,
        },
        Err(_) => WakeHandle {
            watcher: None,
            started: false,
        },
    }
}

#[cfg(not(windows))]
pub fn start_apple_wake_watcher<F>(_on_nearby: F) -> WakeHandle
where
    F: Fn() + Send + Sync + 'static,
{
    WakeHandle { started: false }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn start_and_drop_wake_watcher_is_safe() {
        let mut handle = start_apple_wake_watcher(|| {});
        handle.stop();
        assert!(!handle.is_started());
    }
}
