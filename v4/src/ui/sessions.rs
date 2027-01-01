//! Session totals use the local ledger. Window percentages are estimates.
use super::*;
use codex_meter::sessions::{Report, Row, Share};

fn duration(minutes: i64) -> String {
    match minutes {
        10080 => "周额度".into(),
        300 => "5 小时".into(),
        43200 => "30 天".into(),
        n => format!("{n} 分钟"),
    }
}
fn estimate(s: &Share) -> String {
    if s.covered == 0 {
        "—".into()
    } else if s.points > 0. && s.points < 0.01 {
        "< 0.01%".into()
    } else {
        format!("≈ {:.2}%", s.points)
    }
}
fn clip(s: &str, w: f32, size: f32) -> String {
    let mut chars = String::new();
    let mut used = 0.;
    for ch in s.chars() {
        let width = if ch.is_ascii() {
            if ch.is_ascii_uppercase() { 0.77 } else { 0.58 }
        } else {
            1.03
        };
        used += width * size;
        if used > w - size {
            chars.push('…');
            return chars;
        }
        chars.push(ch);
    }
    chars
}
impl Model {
    fn session_minutes(&self, report: &Report) -> i64 {
        if report.durations.contains(&self.location.minutes) {
            self.location.minutes
        } else {
            report.durations.first().copied().unwrap_or(10080)
        }
    }
    pub(super) fn session_count(&self) -> usize {
        let Some(rep) = &self.sessions else { return 0 };
        let rows = rep.rows(!self.location.split);
        match self.location.thread {
            None => rows.len(),
            Some(id) => rows
                .iter()
                .find(|r| r.id == id)
                .map_or(0, |r| r.count(self.session_minutes(rep))),
        }
    }
    pub(super) fn clamp_sessions(&mut self, h: f32) {
        let y = 58. + (h - 640.).clamp(0., 260.) * 0.12;
        let count = capacity(h, y, self.location.thread.is_some());
        self.location.offset = self
            .location
            .offset
            .min(self.session_count().saturating_sub(count));
    }
}
fn capacity(h: f32, y: f32, detail: bool) -> usize {
    if detail {
        ((h - y - 438.) / 36.).floor().max(1.) as usize
    } else {
        ((h - y - 234.) / 56.).floor().max(1.) as usize
    }
}

impl Ui<'_> {
    pub(super) fn session_page(&mut self, x: f32, y: f32, w: f32) {
        let (m, p) = (self.m, self.p);
        let Some(report) = m.sessions.as_ref() else {
            self.heading(
                x,
                y,
                w,
                "会话用量",
                "按本机记录归集请求，额度按可核对的读数变化估算。",
            );
            if m.session_error {
                self.text(
                    "会话统计暂时不可用",
                    rect(x, y + 167., w, 33.),
                    17,
                    true,
                    p.fg,
                    C,
                );
                self.pill(
                    rect(x + w / 2. - 59., y + 217., 118., 34.),
                    A::SessionRetry,
                    "重新读取",
                    true,
                );
            } else {
                self.text(
                    "正在核对会话和额度记录…",
                    rect(x, y + 167., w, 33.),
                    15,
                    false,
                    p.muted,
                    C,
                );
            }
            return;
        };
        let mins = m.session_minutes(report);
        let loc = &m.location;
        if let Some(id) = loc.thread {
            self.pill(rect(x, y, 92., 30.), A::Back, "‹ 返回列表", true);
            self.duration_tabs(report, x, y, w, mins);
            if let Some(row) = report.rows(!loc.split).iter().find(|row| row.id == id) {
                self.session_detail(x, y, w, row, mins);
            } else {
                self.text(
                    "这条会话已不在最新统计中",
                    rect(x, y + 138., w, 34.),
                    16,
                    false,
                    p.soft,
                    C,
                );
            }
            return;
        }
        let hint = if m.session_error {
            "会话统计暂时无法更新，显示上一次结果。"
        } else if m.data.cached || m.data.error.is_some() {
            "本机尚未核对完成，当前为已保存的统计。"
        } else if m
            .data
            .snapshot
            .as_ref()
            .is_some_and(|s| s.revision != report.revision)
        {
            "正在更新，以下为上次统计。"
        } else {
            "本机全部历史 · 按额度读数变化分摊，点开查看每轮消耗。"
        };
        self.heading(x, y, w, "会话消耗", hint);
        self.pill(
            rect(x + w - 193., y + 5., 103., 33.),
            A::GroupSessions(true),
            "合并子代理",
            !loc.split,
        );
        self.pill(
            rect(x + w - 86., y + 5., 86., 33.),
            A::GroupSessions(false),
            "单独统计",
            loc.split,
        );
        self.pill(
            rect(x, y + 81., 82., 30.),
            A::SortSessions(false),
            "最近活动",
            !loc.by_quota,
        );
        self.pill(
            rect(x + 87., y + 81., 90., 30.),
            A::SortSessions(true),
            "额度从高到低",
            loc.by_quota,
        );
        self.duration_tabs(report, x, y + 81., w, mins);
        let count = capacity(self.h, y, false);
        let n = m.session_count();
        let off = loc.offset.min(n.saturating_sub(count));
        let end = (off + count).min(n);
        let top = y + 127.;
        let cols = [0., 0.37, 0.49, 0.65, 0.815, 1.];
        let cell = |j: usize, t: f32, h: f32| {
            rect(x + w * cols[j], t, (cols[j + 1] - cols[j]) * w - 9., h)
        };
        for (i, t) in [
            "会话 / 最后活动",
            "请求",
            "总 Token",
            "API 等值",
            "估算消耗",
        ]
        .iter()
        .enumerate()
        {
            self.text(
                t,
                cell(i, top, 24.),
                12,
                false,
                p.soft,
                if i == 0 { L } else { R },
            );
        }
        self.line(x, top + 30., w);
        for (i, idx) in (off..end).enumerate() {
            let Some(row) = report.at(!loc.split, mins, loc.by_quota, idx) else {
                break;
            };
            let ty = top + 31. + 56. * i as f32;
            let share = row.share(mins);
            let value = estimate(&share);
            let aria = if self.accessible.is_some() {
                format!(
                    "{}，{} 次请求，{} Token，API 等值 {}，{}估算 {}，覆盖 {} 笔",
                    row.name,
                    row.totals.calls,
                    commas(row.totals.tokens),
                    price(&row.totals),
                    duration(mins),
                    if share.covered == 0 {
                        "样本不足"
                    } else {
                        &value
                    },
                    share.covered
                )
            } else {
                String::new()
            };
            let r = rect(x - 8., ty + 2., w + 16., 52.);
            if self.target(r, A::Thread(row.id), &aria, false) {
                self.fill(r, 8., p.hover);
            }
            let col = cell(0, ty + 5., 24.);
            self.text(
                &clip(&row.name, col.right - col.left, 14.),
                col,
                14,
                true,
                p.fg,
                L,
            );
            let time = stamp(row.last, "%m/%d %H:%M");
            let tag = if row.children > 0 {
                format!("{time} · 含 {} 个子代理", row.children)
            } else if row.child {
                format!("{time} · 子代理")
            } else {
                time
            };
            self.text(&tag, cell(0, ty + 29., 20.), 11, false, p.soft, L);
            let t = &row.totals;
            for (j, value) in [commas(t.calls), brief(t.tokens), price(t)]
                .iter()
                .enumerate()
            {
                self.text(
                    value,
                    cell(j + 1, ty, 55.),
                    if w < 730. { 12 } else { 14 },
                    false,
                    p.muted,
                    R,
                );
            }
            let sub = if share.covered == 0 {
                "未覆盖".to_owned()
            } else {
                let cycles = row.count(mins);
                format!(
                    "{cycles} 轮{}",
                    if share.covered < t.calls {
                        " · 部分"
                    } else {
                        ""
                    }
                )
            };
            self.text(
                &value,
                cell(4, ty + 6., 24.),
                if w < 700. { 14 } else { 16 },
                true,
                if share.covered > 0 { p.teal } else { p.soft },
                R,
            );
            self.text(&sub, cell(4, ty + 29., 20.), 11, false, p.soft, R);
            self.line(x, ty + 55., w);
        }
        if n == 0 {
            self.text(
                "暂无可确认的会话记录",
                rect(x, top + 90., w, 33.),
                15,
                false,
                p.muted,
                C,
            );
        }
        self.session_footer(
            x,
            w,
            off,
            end,
            n,
            count,
            "跨轮累计可超过 100%。— 表示读数不足。",
        );
    }
    fn duration_tabs(&mut self, r: &Report, x: f32, y: f32, w: f32, selected: i64) {
        let tabs = if r.durations.is_empty() {
            &[10080i64][..]
        } else {
            &r.durations[..r.durations.len().min(3)]
        };
        for (i, &n) in tabs.iter().enumerate() {
            let width = 78.;
            self.pill(
                rect(x + w - (tabs.len() - i) as f32 * 80., y, width, 30.),
                A::WindowMinutes(n),
                &duration(n),
                selected == n,
            );
        }
    }
    fn session_footer(
        &mut self,
        x: f32,
        w: f32,
        offset: usize,
        end: usize,
        n: usize,
        count: usize,
        note: &str,
    ) {
        let y = self.h - 53.;
        self.text(note, rect(x, y, w - 180., 30.), 12, false, self.p.soft, L);
        self.text(
            &format!("{} – {} / {}", if n == 0 { 0 } else { offset + 1 }, end, n),
            rect(x + w - 194., y, 115., 30.),
            13,
            false,
            self.p.muted,
            R,
        );
        self.button(
            rect(x + w - 70., y, 30., 30.),
            A::Navigate(-(count as i32)),
            Icon::Left,
            "上一页",
            offset > 0,
        );
        self.button(
            rect(x + w - 32., y, 30., 30.),
            A::Navigate(count as i32),
            Icon::Right,
            "下一页",
            end < n,
        );
    }
    fn session_detail(&mut self, x: f32, y: f32, w: f32, row: &Row, mins: i64) {
        let (m, p) = (self.m, self.p);
        let t = &row.totals;
        let share = row.share(mins);
        let title = clip(&row.name, w, 21.);
        self.text(&title, rect(x, y + 43., w, 35.), 21, true, p.fg, L);
        let group = if row.children > 0 {
            format!("含 {} 个子代理", row.children)
        } else if row.child {
            "子代理".to_owned()
        } else {
            "单独会话".to_owned()
        };
        let dates = format!(
            "{} – {}   ·   {}   ·   编号 {}",
            stamp(row.first, "%Y/%m/%d %H:%M"),
            stamp(row.last, "%Y/%m/%d %H:%M"),
            group,
            &format!("{:032x}", row.id)[..8]
        );
        self.text(&dates, rect(x, y + 79., w, 25.), 12, false, p.muted, L);
        self.text(
            &format!("累计消耗 · {} · {} 轮", duration(mins), row.count(mins)),
            rect(x, y + 121., w * 0.49, 23.),
            13,
            false,
            p.muted,
            L,
        );
        let val = if share.covered > 0 {
            estimate(&share)
        } else {
            "暂无法估算".to_owned()
        };
        self.text(
            &val,
            rect(x, y + 145., w * 0.52, 50.),
            if share.covered > 0 { 34 } else { 23 },
            true,
            if share.covered > 0 { p.teal } else { p.fg },
            L,
        );
        let covered = format!(
            "覆盖 {} / {} 笔请求",
            commas(share.covered),
            commas(t.calls)
        );
        self.text(
            &covered,
            rect(x + w * 0.48, y + 139., w * 0.52, 26.),
            14,
            true,
            p.fg,
            R,
        );
        let missing = if m.session_error || m.data.error.is_some() || m.data.cached {
            "未更新，显示已保存的统计"
        } else if m.data.snapshot.as_ref().is_some_and(|s| {
            m.sessions
                .as_ref()
                .is_some_and(|r| s.revision != r.revision)
        }) {
            "正在重新核对会话用量"
        } else if share.covered == 0 {
            "没有连续且可核对的额度变化"
        } else if share.covered < t.calls {
            "仅统计有读数覆盖的部分"
        } else {
            "请求均有可比读数"
        };
        self.text(
            missing,
            rect(x + w * 0.48, y + 166., w * 0.52, 23.),
            12,
            false,
            p.muted,
            R,
        );
        self.line(x, y + 205., w);
        for (i, (label, value)) in [
            ("总 Token", brief(t.tokens)),
            ("净用量", brief(t.net)),
            ("缓存命中率", ratio(t)),
            ("API 等值", price(t)),
        ]
        .into_iter()
        .enumerate()
        {
            let width = w * 0.253;
            let left = x + i as f32 * width;
            self.text(
                label,
                rect(left, y + 221., width - 10., 24.),
                13,
                false,
                p.muted,
                L,
            );
            self.text(
                &value,
                rect(left, y + 249., width - 10., 30.),
                if w < 695. { 18 } else { 20 },
                true,
                p.fg,
                L,
            );
        }
        let summary = format!(
            "输入 {}    ·    缓存读取 {}    ·    输出 {}    ·    待计价 {} 笔",
            brief(t.input),
            brief(t.cache),
            brief(t.output),
            t.unpriced
        );
        self.text(&summary, rect(x, y + 284., w, 24.), 12, false, p.muted, L);
        let top = y + 324.;
        let count = capacity(self.h, y, true);
        let n = row.count(mins);
        let off = m.location.offset.min(n.saturating_sub(count));
        let end = n.min(off + count);
        for (i, label) in ["重置时间", "套餐", "覆盖请求", "分摊依据", "估算消耗"]
            .into_iter()
            .enumerate()
        {
            self.text(
                label,
                session_cell(x, w, top, i, 26.),
                12,
                false,
                p.soft,
                if i == 0 { L } else { R },
            );
        }
        self.line(x, top + 31., w);
        for (i, (cycle, share)) in row
            .cycles
            .iter()
            .rev()
            .filter(|(k, _)| k.minutes == mins)
            .skip(off)
            .take(count)
            .enumerate()
        {
            let plan = plan_name(&cycle.plan);
            let method = if share.by_tokens {
                "含 Token 分摊"
            } else {
                "API 等值"
            };
            let ty = top + 32. + i as f32 * 36.;
            for (j, value) in [
                stamp(cycle.reset * 1000, "%Y/%m/%d %H:%M"),
                plan.to_owned(),
                commas(share.covered),
                method.into(),
                estimate(share),
            ]
            .iter()
            .enumerate()
            {
                self.text(
                    value,
                    session_cell(x, w, ty, j, 36.),
                    if w < 710. { 12 } else { 13 },
                    j == 4,
                    if j == 4 { p.teal } else { p.fg },
                    if j == 0 { L } else { R },
                );
            }
            self.line(x, ty + 35., w);
        }
        if n == 0 {
            self.text(
                "本时长没有可分摊的消耗，Token 和费用仍计入本机会话。",
                rect(x, top + 39., w, 33.),
                13,
                false,
                p.muted,
                L,
            );
        }
        let note = if share.anonymous {
            "按套餐和重置时间匹配，按本机用量分摊。跨设备使用会影响估算。"
        } else {
            "按读数之间的 API 等值分摊，缺价时改按 Token 分摊。"
        };
        self.session_footer(x, w, off, end, n, count, note);
    }
}
fn session_cell(x: f32, w: f32, y: f32, i: usize, h: f32) -> Rect {
    let cols = [0., 0.28, 0.45, 0.61, 0.82, 1.];
    rect(x + w * cols[i] + 1., y, w * (cols[i + 1] - cols[i]) - 9., h)
}
