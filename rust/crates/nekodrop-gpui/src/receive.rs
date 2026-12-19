// SPDX-License-Identifier: GPL-2.0-only
use super::*;
use serde_json::json;
use nekodrop_core::l10n::L;

fn char_w(c: char, size: f32) -> f32 {
    if (c as u32) >= 0x2E80 { size } else { 0.55 * size }
}
// Greedy wrap for translated hint sentences inside the popup's fixed width.
fn wrap(text: &str, width: f32, size: f32) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    let mut line = String::new();
    let mut w = 0.;
    for ch in text.chars() {
        let cw = char_w(ch, size);
        if w + cw > width && !line.is_empty() {
            if ch.is_whitespace() {
                out.push(line.clone());
                line.clear();
                w = 0.;
                continue;
            }
            if let Some(idx) = line.rfind(' ') {
                if idx > 0 && line[..idx].chars().count() > 10 {
                    let tail = line[idx + 1..].to_owned();
                    out.push(line[..idx].to_owned());
                    line = tail;
                    w = line.chars().map(|c| char_w(c, size)).sum();
                } else {
                    out.push(line.clone());
                    line.clear();
                    w = 0.;
                }
            } else {
                out.push(line.clone());
                line.clear();
                w = 0.;
            }
        }
        line.push(ch);
        w += cw;
    }
    out.push(line);
    let lines: Vec<String> = out.into_iter().map(|l| l.trim().to_owned()).filter(|l| !l.is_empty()).collect();
    if lines.is_empty() { vec![String::new()] } else { lines }
}
fn change(mode: usize) -> serde_json::Value {
    match mode {
        0 => json!({"Discoverable":false}),
        1 => json!({"Discoverable":true,"Receive":"contacts"}),
        _ => json!({"Discoverable":true,"Receive":"everyone"}),
    }
}
impl Ui {
    pub(super) fn receive_menu(&self, root: Div, w: &Window, cx: &mut Context<Self>) -> Div {
        let enabled = self.options.get(10) == Some(&true);
        let signed = self.state.apple_present;
        let mode = if self.options.first() == Some(&false) {
            0
        } else if enabled && signed && self.contacts {
            1
        } else {
            2
        };
        let mut root = root.child(click(
            at(if skin::mac(){96.}else{42.}, 5.5, 28., 28.).child(radar::mark(
                14.,
                14.,
                if mode == 0 { 0x888888 } else { TEAL },
            )),
            71001,
            cx,
            |s, _, _| {
                s.quick_popup = None;
                if s.recv_popup.take().is_none() {
                    s.recv_popup = Some(Instant::now())
                }
            },
        ));
        let Some(start) = self.recv_popup else {
            return root;
        };
        let fade = if self.still {
            1.
        } else {
            (start.elapsed().as_secs_f32() / 0.15).min(1.)
        };
        if fade < 1. {
            w.request_animation_frame()
        }
        let hint = if !enabled {
            L::t("recv.enableHint")
        } else if !signed {
            L::t("recv.needIdentity")
        } else {
            String::new()
        };
        let mut y = 34.;
        let mut menu = div().child(strong(txt(12., 20., 224., L::t("recv.title"), 12., INK)));
        let titles = [
            L::t("recv.off"),
            L::t("aid.contacts"),
            L::t("recv.everyone"),
        ];
        for (i, title) in titles.into_iter().enumerate() {
            if i == 1 && !enabled {
                continue;
            }
            let on = i == mode;
            let mut row = at(12., y, 238., 32.)
                .child(
                    at(8., 10., 12., 12.)
                        .rounded_full()
                        .border(px(1.5))
                        .border_color(rgb(if on { TEAL } else { SUB })),
                )
                .child(txt(28., 16., 200., title, 13., INK));
            if on {
                row = row.child(radar::disc(14., 16., 3., TEAL))
            }
            menu = menu.child(click(row, 71010 + i, cx, move |s, w, cx| {
                s.recv_popup = None;
                if i == 1 && !s.state.apple_present {
                    s.navigate(Some(2),w,cx);
                    return;
                }
                if s.demo {
                    s.options[0] = i != 0;
                    if i != 0 {
                        s.contacts = i == 1;
                    }
                } else {
                    s.dispatch(live::Action::Settings(change(i)))
                }
            }));
            y += 32.;
        }
        if !hint.is_empty() {
            let lines = wrap(&hint, 238., 11.);
            let h = lines.len() as f32 * 16.;
            menu = menu.child(
                at(12., y + 6., 238., h)
                    .flex()
                    .flex_col()
                    .children(lines.into_iter().map(|l| {
                        div()
                            .text_size(px(11.))
                            .line_height(px(16.))
                            .text_color(rgb(SUB))
                            .whitespace_nowrap()
                            .child(l)
                    })),
            );
            y += h + 6.;
        }
        root = root.child(div().absolute().size_full().occlude().on_mouse_down(
            MouseButton::Left,
            cx.listener(|s, _, _, cx| {
                s.recv_popup = None;
                cx.notify()
            }),
        ));
        root.child(
            panel(12., 44.-6.*(1.-motion::ease(fade)), 264., y + 12., 12., BG)
                .occlude()
                .shadow_lg()
                .opacity(fade)
                .child(menu),
        )
    }
}
#[cfg(test)]
mod tests {
    use super::{change, json};
    #[test]
    fn off_preserves_last_policy() {
        assert_eq!(change(0), json!({"Discoverable":false}));
        assert_eq!(change(1)["Receive"], "contacts");
        assert_eq!(change(2)["Receive"], "everyone");
    }
}
