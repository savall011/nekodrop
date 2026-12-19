// SPDX-License-Identifier: GPL-2.0-only
use nekodrop_core::{runtime::CoreRuntime, settings::Settings};
use nekodrop_win_platform::ble::{self, QuickShareBleHandle, WakeHandle};
use serde_json::{Value, json};
use tokio::sync::mpsc;

pub enum Signal {
    Wake,
    Peer(Value),
    Nudge,
}
pub struct Radio {
    sender: mpsc::Sender<Signal>,
    pub events: mpsc::Receiver<Signal>,
    wake: Option<WakeHandle>,
    quick: Option<QuickShareBleHandle>,
}
impl Radio {
    pub fn new(live: bool) -> Self {
        let (sender, events) = mpsc::channel(128);
        let tx = sender.clone();
        let wake = live.then(|| {
            ble::start_apple_wake_watcher(move || {
                let _ = tx.try_send(Signal::Wake);
            })
        });
        Self {
            sender,
            events,
            wake,
            quick: None,
        }
    }
    pub fn configure(&mut self, core: &CoreRuntime, s: &Settings, on: bool) {
        if !s.quick_share_on || self.wake.is_none() {
            if let Some(q) = self.quick.take() {
                q.stop()
            }
            return;
        }
        let tx = self.sender.clone();
        let nudge = tx.clone();
        let q=self.quick.get_or_insert_with(||ble::start_quickshare_ble(move|p|{
 if !p.bt_mac.is_empty()&&!p.name.is_empty(){
 let _=tx.try_send(Signal::Peer(json!({"protocol":"quickshare","id":p.endpoint_id_hex,"name":p.name,"type":p.device_type,"mac":p.bt_mac})));
 }
 },move||{let _=nudge.try_send(Signal::Nudge);},|line|eprintln!("Quick Share: {line}")));
        q.configure(true, &s.device_name, None, None);
        q.set_discoverable(s.discoverable);
        q.set_looking(on);
        self.proxy(core)
    }
    pub fn yield_ble(&self, on: bool) {
        if let Some(q) = &self.quick {
            q.set_radio_yield(on);
        }
    }
    pub fn look(&self, on: bool) {
        if let Some(q) = &self.quick {
            q.set_looking(on)
        }
    }
    pub fn proxy(&self, core: &CoreRuntime) {
        if let Some(q) = &self.quick {
            let _ = core.protocol(
                "quickshare.proxy",
                &json!({"protocol":"quickshare","port":q.proxy_port,"token":q.proxy_token}),
            );
        }
    }
    pub fn ready(&self, s: &Settings, v: &Value) {
        if let Some(q) = &self.quick {
            let id = v["endpoint_id"].as_str().unwrap_or("");
            if id.len() != 8 || !id.bytes().all(|b| b.is_ascii_hexdigit()) {
                return;
            }
            if let Ok(id) = u32::from_str_radix(id, 16) {
                q.configure(
                    s.quick_share_on,
                    &s.device_name,
                    Some(id.to_be_bytes()),
                    v["port"].as_u64().and_then(|p| p.try_into().ok()),
                );
            }
        }
    }
    pub async fn handle(&self, sig: Signal, core: &CoreRuntime, looking: bool) {
        match sig {
            Signal::Wake => {
                if let Some(link) = core.service_link() {
                    let status = link.last_state().unwrap_or_default();
                    if status.get("effectiveMode").unwrap_or(&status["mode"]) == "ondemand" {
                        link.wake_from_ble(true).await;
                    }
                }
            }
            Signal::Peer(v) if looking => {
                let _ = core.protocol("quickshare.peer", &v);
            }
            Signal::Nudge => {
                let _ = core.protocol("quickshare.nudge", &json!({"protocol":"quickshare"}));
            }
            _ => {}
        }
    }
}
impl Drop for Radio {
    fn drop(&mut self) {
        if let Some(q) = self.quick.take() {
            q.stop()
        }
        if let Some(mut w) = self.wake.take() {
            w.stop()
        }
    }
}
