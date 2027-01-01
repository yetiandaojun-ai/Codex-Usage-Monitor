//! A single layout describes both the drawing and the hit regions. All sizes in DIPs.
#![allow(clippy::too_many_arguments)]
mod sessions;
use crate::{
    canvas::{Canvas, Rect, rect},
    icons::{self, Icon},
    worker::Data,
};
use chrono::{DateTime, Days, FixedOffset, NaiveDate, Utc};
use codex_meter::{model::Limit, report::Totals};
use std::{cell::RefCell, sync::Arc};
use windows::Win32::Graphics::DirectWrite::{
    DWRITE_TEXT_ALIGNMENT as Align, DWRITE_TEXT_ALIGNMENT_CENTER as C,
    DWRITE_TEXT_ALIGNMENT_LEADING as L, DWRITE_TEXT_ALIGNMENT_TRAILING as R,
};

#[derive(Clone, Copy, Default, PartialEq, Eq, Debug)]
pub enum Kind {
    #[default]
    Main,
    Mini,
}
#[derive(Clone, Copy, Default, PartialEq, Eq, Debug)]
pub enum Page {
    #[default]
    Overview,
    Forecast,
    Records,
    Sessions,
    Cost,
    Periods,
    Status,
    Settings,
    Detail,
}
impl Page {
    fn name(self) -> &'static str {
        match self {
            Self::Overview => "用量总览",
            Self::Forecast => "用量预测",
            Self::Records => "用量记录",
            Self::Sessions => "会话用量",
            Self::Cost => "费用分析",
            Self::Periods => "额度周期",
            Self::Settings => "设置",
            Self::Status => "数据状态",
            Self::Detail => "用量明细",
        }
    }
}
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Action {
    Minimize,
    Maximize,
    Close,
    Show,
    Mini,
    Tray,
    Quit,
    Refresh,
    CheckQuota,
    OnlineToggle,
    HoverBar(usize),
    Thread(u128),
    GroupSessions(bool),
    WindowMinutes(i64),
    SortSessions(bool),
    SessionRetry,
    Scroll(i32),
    Key(u32),
    Page(Page),
    Back,
    Forward,
    TogglePanel,
    Theme,
    SetTheme(bool),
    Span(usize),
    Metric(usize),
    Day(usize),
    Date(NaiveDate),
    Month(usize),
    Tab(usize),
    Navigate(i32),
    Deep,
    Interval(u64),
    OnClose(bool),
    SelectLimit(usize),
    CostRange(usize),
    All,
}
use Action as A;
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Hit {
    Drag,
    Button(Action),
    Blank,
}

// A command can be shown more than once. A row number, a chart index and
// the size of a page can all change without changing the control itself.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Area {
    Sidebar,
    Title,
    Body(Page),
    ForecastSummary,
    Chart,
    Mini,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Key {
    Command(Action),
    Day(NaiveDate),
    Month(NaiveDate),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ControlId(Area, Key);
impl ControlId {
    pub fn sidebar(self) -> bool {
        self.0 == Area::Sidebar
    }
}

#[derive(Debug, Clone)]
pub struct Control {
    pub id: ControlId,
    pub action: Action,
    pub rect: Rect,
    pub name: String,
    pub value: String,
    pub selected: bool,
    pub focused: bool,
    pub enabled: bool,
}

type Labels = Vec<(Rect, String)>;

#[derive(Default)]
struct Accessible {
    controls: Vec<Control>,
    labels: RefCell<Labels>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Location {
    pub thread: Option<u128>,
    pub split: bool,
    pub by_quota: bool,
    pub minutes: i64,
    pub page: Page,
    pub detail: String,
    pub monthly: bool,
    pub offset: usize,
    pub cost_range: usize,
}
#[derive(Clone)]
pub struct Model {
    pub sessions: Option<Arc<codex_meter::sessions::Report>>,
    pub session_error: bool,
    pub online: crate::online::State,
    pub can_connect: bool,
    pub dark: bool,
    pub compact: bool,
    pub close_tray: bool,
    pub interval: u64,
    pub data: Arc<Data>,
    pub location: Location,
    pub past: Vec<Location>,
    pub future: Vec<Location>,
    pub span: usize,
    pub metric: usize,
    pub limit: usize,
    pub focus: Option<ControlId>,
}
impl Default for Model {
    fn default() -> Self {
        Self {
            sessions: None,
            session_error: false,
            online: Default::default(),
            can_connect: false,
            dark: true,
            compact: false,
            close_tray: false,
            interval: 3,
            data: Arc::default(),
            location: Default::default(),
            past: vec![],
            future: vec![],
            span: 7,
            metric: 0,
            limit: usize::MAX,
            focus: None,
        }
    }
}
impl Model {
    pub fn go(&mut self, new: Location) {
        if self.location != new {
            self.past.push(std::mem::replace(&mut self.location, new));
            if self.past.len() > 50 {
                self.past.remove(0);
            }
            self.future.clear();
        }
    }
    pub fn action(&mut self, a: Action) {
        match a {
            A::Page(page) => self.go(Location {
                page,
                ..Default::default()
            }),
            A::Back => {
                if let Some(v) = self.past.pop() {
                    self.future.push(std::mem::replace(&mut self.location, v));
                }
            }
            A::Forward => {
                if let Some(v) = self.future.pop() {
                    self.past.push(std::mem::replace(&mut self.location, v));
                }
            }
            A::Theme => self.dark = !self.dark,
            A::SetTheme(v) => self.dark = v,
            A::TogglePanel => self.compact = !self.compact,
            A::Span(n) => self.span = n,
            A::Metric(n) => self.metric = n,
            A::Tab(n) => {
                self.location.monthly = n == 1;
                self.location.offset = 0;
            }
            A::Thread(id) => {
                self.go(Location {
                    page: Page::Sessions,
                    thread: Some(id),
                    offset: 0,
                    ..self.location.clone()
                });
            }
            A::GroupSessions(group) => {
                self.location.split = !group;
                self.location.offset = 0;
            }
            A::WindowMinutes(mins) => {
                self.location.minutes = mins;
                self.location.offset = 0;
            }
            A::SortSessions(by_quota) => {
                self.location.by_quota = by_quota;
                self.location.offset = 0;
            }
            A::Day(i) => {
                if let Some(row) = self.data.days.get(i) {
                    self.detail(row.day.clone(), false)
                }
            }
            A::Month(i) => {
                if let Some(row) = self.data.months.get(i) {
                    self.detail(row.day.clone(), true)
                }
            }
            A::Date(date) => self.detail(date.to_string(), false),
            A::HoverBar(i) => self.detail(chart_date(self, i).to_string(), false),
            A::All => self.detail(String::new(), false),
            A::Navigate(delta) => self.shift(delta),
            A::Scroll(n) => self.shift(-n.clamp(-5, 5)),
            A::Interval(v) => self.interval = v,
            A::OnClose(v) => self.close_tray = v,
            A::SelectLimit(i) => self.limit = i,
            A::CostRange(i) => self.location.cost_range = i,
            _ => {}
        }
    }
    fn shift(&mut self, delta: i32) {
        let n = match self.location.page {
            Page::Sessions => self.session_count(),
            Page::Records => {
                if self.location.monthly {
                    self.data.months.len()
                } else {
                    self.data.days.len()
                }
            }
            Page::Periods => self.data.periods.len(),
            _ => return,
        };
        self.location.offset = self
            .location
            .offset
            .saturating_add_signed(delta as isize)
            .min(n.saturating_sub(1));
    }
    fn detail(&mut self, s: String, monthly: bool) {
        self.go(Location {
            page: Page::Detail,
            detail: s,
            monthly,
            ..Default::default()
        });
    }
}

#[derive(Clone, Copy)]
struct Palette {
    bg: u32,
    rail: u32,
    fg: u32,
    muted: u32,
    soft: u32,
    hover: u32,
    sel: u32,
    line: u32,
    bar: u32,
    teal: u32,
    solid: u32,
    warn: u32,

    ghost: u32,
}
fn colors(dark: bool) -> Palette {
    if dark {
        Palette {
            bg: 0x202020,
            rail: 0x181818,
            fg: 0xf1f1f1,
            muted: 0xb4b4b4,
            soft: 0x979797,
            hover: 0x2b2b2b,
            sel: 0x323232,
            line: 0x373737,
            bar: 0x426c67,
            teal: 0x65cfbc,
            solid: 0x5ac4b3,
            warn: 0xe7b567,

            ghost: 0x585858,
        }
    } else {
        Palette {
            bg: 0xffffff,
            rail: 0xf7f7f7,
            fg: 0x202020,
            muted: 0x606060,
            soft: 0x727272,
            hover: 0xeeeeee,
            sel: 0xe9e9e9,
            line: 0xe6e6e6,
            bar: 0xa8d9d1,
            teal: 0x08796b,
            solid: 0x198f7e,
            warn: 0x965c17,

            ghost: 0xb9b9b9,
        }
    }
}
struct Ui<'a> {
    c: Option<&'a Canvas>,
    m: &'a Model,
    p: Palette,
    w: f32,
    h: f32,
    point: Option<(f32, f32)>,
    result: Hit,
    hover: Option<Action>,
    pressed: Option<Action>,
    max: bool,
    area: Area,
    focusable: Vec<(ControlId, Action)>,
    focus_rect: Option<Rect>,
    accessible: Option<Accessible>,
    tip: Option<(Rect, &'static str)>,
}
fn inside(r: Rect, x: f32, y: f32) -> bool {
    x >= r.left && x < r.right && y >= r.top && y < r.bottom
}
impl Ui<'_> {
    fn fill(&self, r: Rect, radius: f32, col: u32) {
        if let Some(c) = self.c {
            c.fill(r, radius, col)
        }
    }
    fn border(&self, r: Rect, radius: f32, col: u32) {
        if let Some(c) = self.c {
            c.border(r, radius, col)
        }
    }
    fn line(&self, x: f32, y: f32, w: f32) {
        self.fill(rect(x, y.floor(), w, 1.), 0., self.p.line)
    }
    fn text(&self, t: &str, r: Rect, size: u16, bold: bool, col: u32, align: Align) {
        if let Some(c) = self.c {
            c.text(t, r, size, bold, col, align)
        } else if let Some(acc) = &self.accessible
            && !t.trim().is_empty()
        {
            acc.labels.borrow_mut().push((r, t.to_owned()));
        }
    }
    fn icon(&self, i: Icon, x: f32, y: f32, s: f32, col: u32) {
        if let Some(c) = self.c {
            icons::draw(c, i, x, y, s, col)
        }
    }
    fn identity(&self, a: Action) -> Option<ControlId> {
        let key = match a {
            A::Day(i) => Key::Day(self.m.data.days.get(i)?.day.parse().ok()?),
            A::Month(i) => {
                let month = &self.m.data.months.get(i)?.day;
                Key::Month(format!("{month}-01").parse().ok()?)
            }
            A::HoverBar(i) => Key::Day(chart_date(self.m, i)),
            A::Navigate(n) => Key::Command(A::Navigate(n.signum())),
            _ => Key::Command(a),
        };
        Some(ControlId(self.area, key))
    }
    fn target(&mut self, r: Rect, a: Action, name: &str, selected: bool) -> bool {
        self.control(r, a, name, selected, true)
    }
    fn control(&mut self, r: Rect, a: Action, name: &str, selected: bool, enabled: bool) -> bool {
        if let Some((x, y)) = self.point {
            if enabled && inside(r, x, y) {
                self.result = Hit::Button(a);
            }
            return false;
        }
        let hover = enabled && self.hover == Some(a);
        if self.c.is_some() && self.m.focus.is_none() {
            return hover;
        }
        let Some(id) = self.identity(a) else {
            return hover;
        };
        let focused = enabled && self.m.focus == Some(id);
        if focused {
            let mut outline = r;
            if matches!(a, A::HoverBar(_)) && r.right - r.left < 40. {
                // Narrow columns share the date-label strip with their neighbours.
                outline.bottom -= 28.;
            }
            self.focus_rect = Some(outline);
        }
        if enabled && self.c.is_none() {
            self.focusable.push((id, a));
        }
        if let Some(acc) = &mut self.accessible {
            let (name, value) = control_text(self.m, a, name);
            acc.controls.push(Control {
                id,
                action: a,
                rect: r,
                name,
                value,
                selected,
                focused,
                enabled,
            });
        }
        hover || (focused && matches!(a, A::HoverBar(_)))
    }
    fn draw_focus(&self) {
        if let Some(r) = self.focus_rect {
            self.border(
                rect(
                    r.left + 1.5,
                    r.top + 1.5,
                    r.right - r.left - 3.,
                    r.bottom - r.top - 3.,
                ),
                6.,
                self.p.teal,
            );
        }
    }
    fn button(&mut self, r: Rect, a: Action, icon: Icon, tip: &'static str, enabled: bool) {
        let p = self.p;
        let name = match a {
            A::Minimize => "最小化",
            A::Maximize if self.max => "还原",
            A::Maximize => "最大化",
            A::Close if self.m.close_tray => "关闭并收至托盘",
            A::Close => "关闭并退出",
            _ => tip,
        };
        let hover = self.control(r, a, name, false, enabled);
        if hover {
            self.fill(
                r,
                6.,
                if a == A::Close {
                    0xc42b1c
                } else if self.pressed == Some(a) {
                    p.sel
                } else {
                    p.hover
                },
            );
            if !tip.is_empty() {
                self.tip = Some((r, tip));
            }
        }
        let s = if matches!(a, A::Minimize | A::Maximize | A::Close) {
            15.
        } else {
            18.
        };
        self.icon(
            icon,
            (r.left + r.right - s) * 0.5,
            (r.top + r.bottom - s) * 0.5,
            s,
            if !enabled {
                p.ghost
            } else if hover && a == A::Close {
                0xffffff
            } else if hover {
                p.fg
            } else {
                p.muted
            },
        );
    }
    fn pill(&mut self, r: Rect, a: Action, t: &str, active: bool) {
        let selected = match a {
            A::OnlineToggle => self.m.online.enabled,
            A::Refresh | A::CheckQuota | A::Deep | A::Page(_) => false,
            _ => active,
        };
        let hover = self.target(r, a, t, selected);
        let p = self.p;
        if active || hover {
            self.fill(r, 7., if active { p.sel } else { p.hover });
        }
        self.text(
            t,
            r,
            13,
            active,
            if active || hover { p.fg } else { p.muted },
            C,
        )
    }
    fn tooltips(&self) {
        if let Some((r, t)) = self.tip {
            let width = t
                .chars()
                .map(|k| if k.is_ascii() { 7. } else { 13. })
                .sum::<f32>()
                + 20.;
            let x = ((r.left + r.right - width) * 0.5)
                .max(6.)
                .min(self.w - width - 6.);
            let y = if r.bottom + 38. < self.h {
                r.bottom + 5.
            } else {
                r.top - 34.
            };
            let area = rect(x, y, width, 28.);
            self.fill(area, 7., self.p.fg);
            self.text(t, area, 12, false, self.p.bg, C);
        }
    }
}
fn today() -> NaiveDate {
    Utc::now()
        .with_timezone(&FixedOffset::east_opt(28800).unwrap())
        .date_naive()
}
fn stamp(ms: i64, fmt: &str) -> String {
    DateTime::from_timestamp_millis(ms)
        .map(|t| {
            t.with_timezone(&FixedOffset::east_opt(28800).unwrap())
                .format(fmt)
                .to_string()
        })
        .unwrap_or_else(|| "—".into())
}
fn commas(n: i64) -> String {
    let s = n.to_string();
    let mut out = String::new();
    for (i, ch) in s.chars().enumerate() {
        if i > 0 && (s.len() - i).is_multiple_of(3) {
            out.push(',');
        }
        out.push(ch);
    }
    out
}
fn brief(n: i64) -> String {
    match n {
        100000000.. => format!("{:.2} 亿", n as f64 / 1e8),
        10000.. => format!("{:.2} 万", n as f64 / 1e4),
        _ => commas(n),
    }
}
fn usd(n: i64) -> String {
    if (1..5_000_000).contains(&n) {
        return "<$0.01".into();
    }
    let v = (n as i128 + 5_000_000) / 10_000_000;
    format!("\x24{}.{:02}", commas((v / 100) as i64), v % 100)
}
fn ratio(t: &Totals) -> String {
    if t.input == 0 {
        "—".into()
    } else {
        format!("{:.2}%", t.cache as f64 * 100. / t.input as f64)
    }
}
fn percent(n: f64) -> String {
    if n.fract().abs() < 0.001 {
        format!("{n:.0}%")
    } else {
        format!("{n:.1}%")
    }
}
fn get_day(m: &Model, d: NaiveDate) -> Option<&Totals> {
    let date = d.to_string();
    // Calendar groups are sorted by descending local date.
    let rows = &m.data.days;
    let index = rows.binary_search_by(|row| date.cmp(&row.day)).ok()?;
    Some(&rows[index].totals).filter(|t| t.calls > 0)
}
fn chart_date(m: &Model, i: usize) -> NaiveDate {
    today() - Days::new(m.span.saturating_sub(i + 1) as u64)
}

fn verified(m: &Model) -> Option<&crate::quota::Live> {
    let l = m.online.live.as_deref()?;
    (m.online.enabled
        && m.online.fault.is_none()
        && l.valid(Utc::now().timestamp_millis())
        && !l.changed(&m.data))
    .then_some(l)
}
fn limits(m: &Model) -> &[Limit] {
    if m.online.enabled {
        return verified(m).map(|v| v.limits.as_slice()).unwrap_or_default();
    }
    m.data
        .snapshot
        .as_ref()
        .filter(|s| !s.clock_regressed)
        .map(|s| s.last_observed.as_slice())
        .unwrap_or_default()
}
fn projection<'a>(m: &'a Model, q: &Limit) -> Option<&'a codex_meter::projection::Projection> {
    let l = verified(m)?;
    let s = m.data.snapshot.as_ref()?;
    if s.clock_regressed
        || m.data.error.is_some()
        || m.data.cached
        || m.data.generation != m.online.epoch
        || l.restricted
        || l.partial
        || !l.identified
    {
        return None;
    }
    let now = Utc::now().timestamp_millis();
    m.data.projections.iter().find(|p| {
        p.official.account == l.owner
            && p.official.ts == l.ts
            && p.official.minutes == q.minutes
            && p.official.reset == q.reset
            && p.official.plan == q.plan
            && p.official.reset * 1000 > now
            && (0..600000).contains(&(now - p.calculated))
    })
}
fn available_readings(m: &Model) -> impl Iterator<Item = &Limit> {
    let now = Utc::now().timestamp_millis();
    limits(m)
        .iter()
        .filter(move |w| w.ts <= now && w.reset > now / 1000)
        .map(|q| projection(m, q).map(|v| &v.effective).unwrap_or(q))
}
fn exhausted(m: &Model) -> Option<&Limit> {
    available_readings(m)
        .filter(|q| q.used >= 100.)
        .max_by_key(|q| q.reset)
}
fn latest(m: &Model) -> Option<&Limit> {
    available_readings(m).min_by_key(|w| {
        (
            w.minutes as usize != m.limit,
            w.used < 100.,
            w.minutes != 10080,
            std::cmp::Reverse(w.minutes),
        )
    })
}
fn meter_conflict(m: &Model) -> bool {
    m.data.snapshot.as_ref().is_some_and(|s| s.ambiguous_meter)
}
fn warning(m: &Model) -> Option<&'static str> {
    if let Some(l) = verified(m) {
        match (l.restricted, l.partial) {
            (true, true) => return Some("账号受限 · 部分窗口资料不全"),
            (true, false) => return Some("账号使用受限"),
            (false, true) => return Some("部分窗口资料不全"),
            (false, false) => {}
        }
    }
    meter_conflict(m).then_some("部分本机额度读数冲突")
}
fn state_text(m: &Model) -> String {
    if !m.online.enabled {
        return if meter_conflict(m) {
            "仅本机 · 部分额度读数冲突".into()
        } else {
            "仅本机 · 未开启在线查额".into()
        };
    }
    if let Some(f) = m.online.fault {
        return crate::quota::fault(f).into();
    }
    if let Some(l) = verified(m) {
        return format!(
            "{} · {} {} · {}",
            warning(m).unwrap_or(if m.online.busy {
                "正在更新"
            } else {
                "在线核对"
            }),
            if l.identified {
                "账号"
            } else {
                "临时标识"
            },
            l.owner.get(..6).unwrap_or("—"),
            stamp(l.ts, "%H:%M:%S")
        );
    }
    if m.online.busy {
        "正在核对账号与额度…".into()
    } else {
        "在线读数已失效，等待更新".into()
    }
}
fn pause_reason(m: &Model) -> String {
    if !m.online.enabled || m.online.fault.is_some() {
        return state_text(m);
    }
    if m.data.error.is_some() {
        return "本机同步失败，预测已暂停".into();
    }
    if m.data.cached {
        return "等待本机核对完成".into();
    }
    if m.data.snapshot.as_ref().is_some_and(|s| s.clock_regressed) {
        return "时钟回拨，预测已暂停".into();
    }
    if let Some(l) = verified(m) {
        if l.restricted {
            return "账号受限，预测已暂停".into();
        }
        if l.partial {
            return "仅显示完整窗口，预测已暂停".into();
        }
        if !l.identified {
            return "缺少稳定账号编号，仅显示额度".into();
        }
        if m.data.prediction_error {
            return "预测核对未完成，稍后重试".into();
        }
        return "正在核对同一周期的请求…".into();
    }
    state_text(m)
}
fn outlook(m: &Model, q: &Limit) -> (String, String, bool) {
    if let Some(other) = exhausted(m) {
        return (
            format!("{}已用尽", quota_name(other)),
            format!("{} 重置", stamp(other.reset * 1000, "%-m 月 %-d 日 %H:%M")),
            true,
        );
    }
    let Some(v) = projection(m, q) else {
        return (pause_reason(m), String::new(), false);
    };
    let f = &v.forecast;
    let n = if let Some(n) = f.remaining {
        format!("预计还能用 {} Token", brief(n))
    } else {
        f.tokens_reason.clone()
    };
    let now = Utc::now().timestamp_millis();
    let (pace, risk) = match f.exhaust_ms {
        Some(_) if now - v.calculated > 60000 => ("等待新的近期样本".into(), false),
        Some(t) if t <= now => ("已到预计时间，等待新读数".into(), true),
        Some(t) if t >= q.reset * 1000 => ("按近期速度可用到重置".into(), false),
        Some(t) => (
            format!("按近期速度，约 {} 用尽", stamp(t, "%-m 月 %-d 日 %H:%M")),
            true,
        ),
        None => (f.pace_reason.clone(), false),
    };
    (n, pace, risk)
}
fn quota_name(limit: &Limit) -> String {
    match limit.minutes {
        10080 => "周额度".into(),
        300 => "5 小时额度".into(),
        v => format!("{v} 分钟额度"),
    }
}
fn plan_name(s: &str) -> &str {
    match s {
        "pro" => "Pro 200",
        "prolite" => "Pro 100",
        "promax" => "Pro 500",
        "plus" => "Plus",
        "" => "套餐未知",
        n => n,
    }
}
fn control_text(m: &Model, a: Action, label: &str) -> (String, String) {
    match a {
        A::Day(i) | A::Month(i) => {
            let rows = if matches!(a, A::Month(_)) {
                &m.data.months
            } else {
                &m.data.days
            };
            if let Some(row) = rows.get(i) {
                let t = &row.totals;
                return (
                    format!("{label} {}", row.day),
                    format!(
                        "{} 次请求，{} Token，缓存命中率 {}，API 等值 {}",
                        commas(t.calls),
                        commas(t.tokens),
                        ratio(t),
                        trend_text(2, Some(t))
                    ),
                );
            }
        }
        A::HoverBar(i) => {
            let date = chart_date(m, i);
            return (
                format!("{} {date}，查看明细", METRICS[m.metric]),
                trend_text(m.metric, get_day(m, date)),
            );
        }
        A::SelectLimit(n) => {
            if let Some(q) = available_readings(m).find(|q| q.minutes as usize == n) {
                return (
                    format!("{} {}", plan_name(&q.plan), quota_name(q)),
                    format!(
                        "剩余 {}，{} 重置",
                        percent(100. - q.used),
                        stamp(q.reset * 1000, "%m/%d %H:%M")
                    ),
                );
            }
        }
        A::All => {
            if let Some(s) = &m.data.snapshot {
                return (
                    label.into(),
                    format!(
                        "{} Token，含未归属 {} 笔",
                        commas(s.totals.tokens),
                        commas(s.totals.unassigned)
                    ),
                );
            }
        }
        A::OnClose(_) => return (format!("关闭主窗口时{label}"), String::new()),
        A::Interval(_) => return (format!("自动刷新 {label}"), String::new()),
        A::OnlineToggle => {
            return (
                label.into(),
                if m.online.enabled {
                    "已开启"
                } else {
                    "已关闭"
                }
                .into(),
            );
        }
        _ => {}
    }
    (label.into(), String::new())
}
fn build<'a>(c: Option<&'a Canvas>, m: &'a Model, w: f32, h: f32) -> Ui<'a> {
    Ui {
        c,
        m,
        p: colors(m.dark),
        w,
        h,
        point: None,
        result: Hit::Blank,
        hover: None,
        pressed: None,
        max: false,
        area: Area::Sidebar,
        focusable: vec![],
        focus_rect: None,
        accessible: None,
        tip: None,
    }
}
pub fn paint(
    c: &Canvas,
    m: &Model,
    k: Kind,
    w: f32,
    h: f32,
    hover: Option<Action>,
    pressed: Option<Action>,
    maximized: bool,
) -> windows::core::Result<()> {
    let mut u = build(Some(c), m, w, h);
    u.hover = hover;
    u.pressed = pressed;
    u.max = maximized;
    c.draw(u.p.bg, |_| {
        u.compose(k);
        u.tooltips();
        u.draw_focus();
    })
}
pub fn hit(m: &Model, k: Kind, w: f32, h: f32, x: f32, y: f32) -> Hit {
    let mut u = build(None, m, w, h);
    u.point = Some((x, y));
    u.compose(k);
    u.result
}
pub fn accessibility(
    m: &Model,
    k: Kind,
    w: f32,
    h: f32,
    maximized: bool,
) -> (Vec<Control>, Labels) {
    let mut u = build(None, m, w, h);
    u.max = maximized;
    u.accessible = Some(Accessible::default());
    u.compose(k);
    let acc = u.accessible.unwrap();
    (acc.controls, acc.labels.into_inner())
}

/// Re-resolve the action against the current layout. Never hand the previous
/// row index or an action from a disappeared or disabled control to Enter.
pub fn validate_focus(m: &mut Model, k: Kind, w: f32, h: f32) -> Option<Action> {
    let id = m.focus?;
    let mut u = build(None, m, w, h);
    u.compose(k);
    let action = u
        .focusable
        .into_iter()
        .find(|(key, _)| *key == id)
        .map(|(_, a)| a);
    if action.is_none() {
        m.focus = None;
    }
    action
}

pub fn focus(m: &Model, k: Kind, w: f32, h: f32, reverse: bool) -> Option<ControlId> {
    let mut u = build(None, m, w, h);
    u.compose(k);
    let v = u.focusable;
    if v.is_empty() {
        return None;
    }
    let index = m.focus.and_then(|a| v.iter().position(|(b, _)| *b == a));
    Some(
        v[match index {
            None if reverse => v.len() - 1,
            None => 0,
            Some(i) if reverse => (i + v.len() - 1) % v.len(),
            Some(i) => (i + 1) % v.len(),
        }]
        .0,
    )
}

impl Ui<'_> {
    fn compose(&mut self, k: Kind) {
        let (w, h, m, p) = (self.w, self.h, self.m, self.p);
        if self.point.is_some_and(|(_, y)| y < 48. || k == Kind::Mini) {
            self.result = Hit::Drag;
        }
        if k == Kind::Mini {
            self.area = Area::Mini;
            self.mini();
            return;
        }
        let sw = if m.compact {
            60.
        } else if w < 950. {
            184.
        } else {
            214.
        };
        self.sidebar(sw);
        self.area = Area::Title;
        self.text(
            m.location.page.name(),
            rect(sw + 22., 0., 130., 48.),
            14,
            true,
            p.fg,
            L,
        );
        let state = if m.data.error.is_some() {
            "同步失败 · 旧快照".into()
        } else if m.data.busy {
            match m.data.progress {
                Some((a, b)) if b > 0 => format!("正在核对 {a} / {b}"),
                _ => "更新中…".into(),
            }
        } else if let Some(s) = &m.data.snapshot {
            format!(
                "{}  {}",
                if m.data.cached {
                    "历史快照"
                } else {
                    "上次更新"
                },
                stamp(s.started_ms, "%H:%M:%S")
            )
        } else {
            "正在读取".into()
        };
        self.text(
            &state,
            rect(w - 426., 0., 163., 48.),
            12,
            false,
            if m.data.error.is_some() {
                p.warn
            } else {
                p.soft
            },
            R,
        );
        let settings = if m.dark { Icon::Sun } else { Icon::Moon };
        self.button(
            rect(w - 253., 8., 32., 32.),
            A::Refresh,
            Icon::Sync,
            "刷新  F5",
            !m.data.busy,
        );
        self.button(
            rect(w - 219., 8., 32., 32.),
            A::Theme,
            settings,
            if m.dark {
                "切换到浅色"
            } else {
                "切换到深色"
            },
            true,
        );
        self.button(
            rect(w - 185., 8., 32., 32.),
            A::Mini,
            Icon::Mini,
            "迷你悬浮窗",
            true,
        );
        self.fill(rect(w - 141., 16., 1., 16.), 0., p.line);
        for (i, (a, ic)) in [
            (A::Minimize, Icon::Minimize),
            (
                A::Maximize,
                if self.max {
                    Icon::Restore
                } else {
                    Icon::Maximize
                },
            ),
            (A::Close, Icon::Close),
        ]
        .iter()
        .enumerate()
        {
            self.button(
                rect(w - 132. + 44. * i as f32, 3., 43., 40.),
                *a,
                *ic,
                "",
                true,
            );
        }
        let width = (w - sw - 2. * ((w - sw) * 0.055).clamp(28., 58.)).min(950.);
        let x = sw + (w - sw - width) * 0.5;
        let y = 58. + (h - 640.).clamp(0., 260.) * 0.12;
        self.area = Area::Body(m.location.page);
        if m.data.snapshot.is_none()
            && !matches!(
                m.location.page,
                Page::Status | Page::Settings | Page::Forecast
            )
        {
            self.loading(x, width);
            if m.online.enabled {
                let msg = latest(m).map_or_else(
                    || state_text(m),
                    |q| {
                        format!(
                            "{}剩余 {}    ·    {}",
                            quota_name(q),
                            percent(100. - q.used),
                            state_text(m)
                        )
                    },
                );
                self.text(&msg, rect(x, y, width, 48.), 15, true, p.fg, L);
            }
            return;
        }
        match m.location.page {
            Page::Overview => self.overview(x, y, width),
            Page::Forecast => self.forecast_page(x, y, width),
            Page::Sessions => self.session_page(x, y, width),
            Page::Records | Page::Periods => self.records(x, y, width),
            Page::Detail | Page::Cost => self.detail(x, y, width),
            Page::Settings => self.settings(x, y, width),
            Page::Status => self.status(x, y, width),
        }
    }
    fn sidebar(&mut self, s: f32) {
        let (m, h, p) = (self.m, self.h, self.p);
        let small = s < 100.;
        self.fill(rect(0., 0., s, h), 0., p.rail);
        self.fill(
            rect(s - 1., 0., 1., h),
            0.,
            if m.dark { 0x2b2b2b } else { 0xededed },
        );
        self.button(
            rect(12., 7., 34., 34.),
            A::TogglePanel,
            Icon::Panel,
            if small {
                "展开侧栏"
            } else {
                "收起侧栏"
            },
            true,
        );
        if !small {
            self.button(
                rect(51., 8., 29., 32.),
                A::Back,
                Icon::Back,
                "后退",
                !m.past.is_empty(),
            );
            self.button(
                rect(82., 8., 29., 32.),
                A::Forward,
                Icon::Forward,
                "前进",
                !m.future.is_empty(),
            );
        } else if !m.past.is_empty() {
            self.button(
                rect(s + 128., 8., 30., 32.),
                A::Back,
                Icon::Back,
                "后退",
                true,
            );
        }
        let page = m.location.page;
        for (i, (to, icon)) in [
            (Page::Overview, Icon::Home),
            (Page::Records, Icon::Calendar),
            (Page::Sessions, Icon::Layers),
            (Page::Cost, Icon::Chart),
            (Page::Periods, Icon::History),
            (Page::Forecast, Icon::Activity),
            (Page::Status, Icon::Database),
            (Page::Settings, Icon::Settings),
        ]
        .into_iter()
        .enumerate()
        {
            let top = if i < 6 {
                63. + 39. * i as f32
            } else {
                h - 160. + 39. * (i - 6) as f32
            };
            let r = rect(10., top, s - 20., 36.);
            let a = A::Page(to);
            let active = to == page;
            let hover = self.target(r, a, to.name(), active);
            if hover || active {
                self.fill(r, 8., if active { p.sel } else { p.hover });
            }
            let color = if active || hover {
                p.fg
            } else if m.dark {
                0xdadada
            } else {
                0x383838
            };
            self.icon(icon, if small { 20. } else { 21. }, top + 8.5, 19., color);
            if !small {
                self.text(
                    to.name(),
                    rect(51., top, s - 66., 36.),
                    14,
                    active,
                    color,
                    L,
                );
            } else if hover {
                self.tip = Some((r, to.name()));
            }
            if to == Page::Status && m.data.error.is_some() {
                self.fill(rect(s - 23., top + 8., 6., 6.), 3., p.warn);
            }
        }
        if !small {
            self.text("最近用量", rect(22., 317., 130., 25.), 12, false, p.soft, L);
            let today = today();
            for (i, row) in m.data.days.iter().take(5).enumerate() {
                let top = 348. + 34. * i as f32;
                if top + 34. > h - 179. {
                    break;
                }
                let Ok(date) = row.day.parse::<NaiveDate>() else {
                    continue;
                };
                let r = rect(10., top, s - 20., 32.);
                let active = page == Page::Detail && m.location.detail == row.day;
                if self.target(r, A::Day(i), "最近用量", active) || active {
                    self.fill(r, 7., if active { p.sel } else { p.hover });
                }
                let label = match (today - date).num_days() {
                    0 => "今天".into(),
                    1 => "昨天".into(),
                    _ => date.format("%-m 月 %-d 日").to_string(),
                };
                self.text(&label, rect(23., top, 82., 32.), 13, active, p.fg, L);
                self.text(
                    &brief(row.totals.tokens),
                    rect(95., top, s - 116., 32.),
                    12,
                    false,
                    p.soft,
                    R,
                );
            }
        }
        let bot = rect(10., h - 65., s - 20., 53.);
        if self.target(
            bot,
            A::All,
            "本机用量合计",
            page == Page::Detail && m.location.detail.is_empty(),
        ) {
            self.fill(bot, 9., p.hover);
            if small {
                self.tip = Some((bot, "本机用量合计"));
            }
        }
        let left = if small { 15. } else { 20. };
        self.fill(
            rect(left, h - 54., 31., 31.),
            16.,
            if m.dark { 0x214f48 } else { 0xd9efea },
        );
        self.icon(Icon::Trend, left + 6., h - 48., 19., p.teal);
        if !small {
            self.text(
                "Codex 用量助手",
                rect(62., h - 59., 139., 22.),
                13,
                true,
                p.fg,
                L,
            );
            self.text(
                "本机用量合计",
                rect(62., h - 38., 130., 18.),
                12,
                false,
                p.soft,
                L,
            );
            self.icon(Icon::Right, s - 27., h - 46., 15., p.soft);
        }
    }
    fn loading(&mut self, x: f32, w: f32) {
        let (m, p) = (self.m, self.p);
        let y = self.h * 0.41;
        let fail = m.data.error.is_some();
        self.icon(
            if fail { Icon::Alert } else { Icon::Database },
            x + w * 0.5 - 15.,
            y - 48.,
            30.,
            if fail { p.warn } else { p.teal },
        );
        self.text(
            if fail {
                "暂时无法读取用量"
            } else {
                "正在整理本机用量"
            },
            rect(x, y, w, 36.),
            22,
            true,
            p.fg,
            C,
        );
        let msg = if fail {
            "请检查数据目录和文件状态。上次完成的统计会保留。"
        } else {
            "首次扫描可能需要一些时间，下次打开会直接读取已保存的结果。"
        };
        self.text(msg, rect(x, y + 38., w, 30.), 13, false, p.muted, C);
        if let Some((a, b)) = m.data.progress
            && b > 0
        {
            self.fill(rect(x + w * 0.5 - 132., y + 87., 264., 6.), 3., p.line);
            self.fill(
                rect(x + w * 0.5 - 132., y + 87., 264. * a as f32 / b as f32, 6.),
                3.,
                p.solid,
            );
            self.text(
                &format!("{a} / {b} 个文件"),
                rect(x, y + 103., w, 24.),
                12,
                false,
                p.soft,
                C,
            );
        } else if fail {
            self.pill(
                rect(x + w * 0.5 - 72., y + 83., 144., 35.),
                A::Page(Page::Status),
                "查看数据状态",
                true,
            );
        }
    }
    fn mini(&mut self) {
        let (w, p, m) = (self.w, self.p, self.m);
        let blocked = exhausted(m);
        let q = blocked.or_else(|| latest(m));
        let alert = warning(m);
        let label = q
            .map(|l| {
                format!(
                    "{}{}",
                    quota_name(l),
                    if blocked.is_some() {
                        "已用尽"
                    } else {
                        "剩余"
                    }
                )
            })
            .unwrap_or("额度读数".into());
        self.text(
            &label,
            rect(17., 8., w - 118., 26.),
            13,
            true,
            if blocked.is_some() { p.warn } else { p.fg },
            L,
        );
        self.button(
            rect(w - 98., 5., 28., 29.),
            A::Refresh,
            Icon::Sync,
            "刷新",
            !m.data.busy,
        );
        self.button(
            rect(w - 66., 5., 28., 29.),
            A::Show,
            Icon::Expand,
            "打开主窗",
            true,
        );
        self.button(
            rect(w - 34., 5., 28., 29.),
            A::Tray,
            Icon::Close,
            "收至托盘",
            true,
        );
        let left = q.map(|v| 100. - v.used);
        self.text(
            &left.map(percent).unwrap_or("—".into()),
            rect(16., 31., 117., 44.),
            31,
            true,
            p.fg,
            L,
        );
        let desc = if let Some(q) = blocked {
            format!("{} 重置", stamp(q.reset * 1000, "%m/%d %H:%M"))
        } else if let Some(warning) = alert
            && (!m.online.enabled || verified(m).is_some())
        {
            warning.into()
        } else if m.online.enabled {
            if let Some(l) = verified(m) {
                if let Some(q) = q
                    && let Some(v) = projection(m, q)
                    && q.used != v.official.used
                {
                    format!("本机更新 {}", stamp(q.ts, "%H:%M:%S"))
                } else {
                    format!("在线核对 {}", stamp(l.ts, "%H:%M:%S"))
                }
            } else if m.online.busy {
                "正在查额…".into()
            } else {
                "在线核验失败".into()
            }
        } else if m.data.error.is_some() {
            "更新失败 · 旧快照".into()
        } else if let Some(q) = q {
            format!("{} 读数", stamp(q.ts, "%m/%d %H:%M"))
        } else {
            "没有有效读数".into()
        };
        self.text(
            &desc,
            rect(112., 40., w - 130., 32.),
            12,
            false,
            if blocked.is_some() || alert.is_some() {
                p.warn
            } else {
                p.muted
            },
            R,
        );
        self.fill(rect(17., 81., w - 34., 5.), 3., p.line);
        if let Some(left) = left {
            self.fill(
                rect(17., 81., (w - 34.) * left as f32 / 100., 5.),
                3.,
                if left > 10. { p.solid } else { p.warn },
            );
        }
        if blocked.is_some()
            && let Some(msg) =
                alert.or_else(|| m.data.error.as_ref().map(|_| "更新失败 · 显示上次读数"))
        {
            self.text(msg, rect(17., 96., w - 34., 26.), 12, false, p.warn, L);
            return;
        }
        let value = get_day(m, today())
            .map(|t| format!("{} Token", brief(t.tokens)))
            .unwrap_or_else(|| "—".into());
        let left_est = q
            .filter(|_| blocked.is_none())
            .and_then(|q| projection(m, q))
            .and_then(|v| v.forecast.remaining);
        let value = left_est
            .map(|n| format!("{} Token", brief(n)))
            .unwrap_or(value);
        self.text(
            if left_est.is_some() {
                "预计可用"
            } else {
                "本机今日"
            },
            rect(17., 96., 65., 26.),
            12,
            false,
            p.soft,
            L,
        );
        self.text(&value, rect(84., 96., w - 101., 26.), 14, true, p.fg, R);
    }
}

impl Ui<'_> {
    fn overview(&mut self, x: f32, y: f32, w: f32) {
        let (m, p, h) = (self.m, self.p, self.h);
        let s = m.data.snapshot.as_ref().unwrap();
        let stretch = (h - 640.).clamp(0., 250.);
        let additional = if m.online.enabled { 39. } else { 0. };
        let a = y + 158. + stretch * 0.19 + additional;
        let b = a + 166. + stretch * 0.22;
        let q = latest(m);
        let left = q.map(|q| 100. - q.used);
        let name = q.map(quota_name).unwrap_or_else(|| "额度".into());
        let label = format!("{name}剩余");
        self.text(&label, rect(x, y, w * 0.55, 26.), 16, true, p.fg, L);
        if let Some(limit) = q {
            let px = x + if limit.minutes == 10080 { 94. } else { 136. };
            self.text(
                plan_name(&limit.plan),
                rect(px, y + 1., 108., 26.),
                13,
                false,
                p.soft,
                L,
            );
        }
        if limits(m).len() > 1 {
            for (i, item) in limits(m)
                .iter()
                .filter(|v| v.reset > Utc::now().timestamp())
                .take(2)
                .enumerate()
            {
                if q.is_some() {
                    self.pill(
                        rect(x + w - 254. + i as f32 * 128., y - 1., 126., 29.),
                        A::SelectLimit(item.minutes as usize),
                        &format!(
                            "{}  {}",
                            quota_name(item),
                            percent(
                                100. - projection(m, item)
                                    .map(|v| v.effective.used)
                                    .unwrap_or(item.used)
                            )
                        ),
                        q.is_some_and(|w| w.minutes == item.minutes),
                    );
                }
            }
        }
        let num = left.map(percent).unwrap_or_else(|| "—".into());
        let value_y = y + 27. + stretch * 0.055;
        let fs = if num.len() > 5 { 40 } else { 47 };
        self.text(&num, rect(x - 2., value_y, 215., 62.), fs, true, p.fg, L);
        if let Some(v) = q {
            let off = self.c.map(|c| c.width(&num, fs, 225.)).unwrap_or(130.) + 13.;
            self.text(
                &format!("已用 {}", percent(v.used)),
                rect(x + off, value_y + 19., 140., 35.),
                14,
                false,
                p.muted,
                L,
            );
            let reset = format!("{} 重置", stamp(v.reset * 1000, "%-m 月 %-d 日  %H:%M"));
            let secs = (v.reset - Utc::now().timestamp()).max(0);
            let eta = if secs >= 86400 {
                format!("还有 {} 天 {} 小时", secs / 86400, secs % 86400 / 3600)
            } else if secs >= 3600 {
                format!("还有 {} 小时 {} 分钟", secs / 3600, secs % 3600 / 60)
            } else {
                format!("还有 {} 分钟", (secs + 59) / 60)
            };
            self.text(
                &eta,
                rect(x + w - 240., value_y + 34., 240., 24.),
                12,
                false,
                p.soft,
                R,
            );
            self.text(
                &reset,
                rect(x + w - 241., value_y + 6., 241., 31.),
                14,
                false,
                p.fg,
                R,
            );
        } else {
            self.text(
                if m.online.enabled {
                    "在线额度待核实"
                } else if s.ambiguous_meter {
                    "同时出现不同额度读数"
                } else if s.clock_regressed {
                    "系统时间变化，请核对时间"
                } else {
                    "暂无有效额度读数"
                },
                rect(x + 62., value_y + 16., w - 64., 38.),
                14,
                false,
                p.muted,
                L,
            );
        }
        let sy = a - 56. - stretch * 0.024 - additional;
        self.fill(rect(x, sy, w, 8.), 4., p.line);
        if let Some(left) = left
            && left > 0.
        {
            self.fill(
                rect(x, sy, w * left as f32 / 100., 8.),
                4.,
                if left <= 10. { p.warn } else { p.solid },
            );
        }
        let source = if m.online.enabled {
            let mut text = state_text(m);
            if q.and_then(|q| projection(m, q))
                .is_some_and(|v| v.inferred && v.forecast.remaining.is_some())
                && w > 685.
            {
                text += " · 含周期匹配样本";
            }
            if let Some(q) = q
                && let Some(v) = projection(m, q)
                && q.used != v.official.used
            {
                text += &format!(
                    " · 在线剩余 {}，已按本机更新",
                    percent(100. - v.official.used)
                );
            }
            text
        } else if m.data.error.is_some() {
            "同步失败，显示上次保存的记录".into()
        } else if let Some(q) = q
            && let Some(msg) = warning(m)
        {
            format!("{} 的日志读数 · {msg}", stamp(q.ts, "%-m 月 %-d 日 %H:%M"))
        } else if let Some(q) = exhausted(m).filter(|b| q.is_some_and(|v| v.minutes != b.minutes)) {
            format!(
                "{}已用尽 · {} 重置（本机日志）",
                quota_name(q),
                stamp(q.reset * 1000, "%m/%d %H:%M")
            )
        } else if let Some(q) = q {
            format!("{} 的日志读数", stamp(q.ts, "%-m 月 %-d 日 %H:%M"))
        } else {
            "等待读取新的额度记录".into()
        };
        self.icon(
            if m.data.error.is_none() {
                Icon::Clock
            } else {
                Icon::Alert
            },
            x,
            sy + 22.,
            15.,
            p.soft,
        );
        self.text(
            &source,
            rect(x + 21., sy + 13., w - 178., 32.),
            12,
            false,
            if m.data.error.is_none() && warning(m).is_none() {
                p.soft
            } else {
                p.warn
            },
            L,
        );
        let r = rect(x + w - 128., sy + 13., 132., 32.);
        let (action, label) = if m.online.enabled || !m.can_connect {
            (A::Page(Page::Forecast), "预测依据")
        } else {
            (A::OnlineToggle, "开启在线查额")
        };
        let on = self.target(r, action, label, false);
        let fg = if on { p.fg } else { p.muted };
        self.text(
            label,
            rect(x + w - 135., sy + 13., 116., 32.),
            13,
            false,
            fg,
            R,
        );
        self.icon(Icon::Right, x + w - 14., sy + 22., 15., fg);
        if m.online.enabled {
            let (n, pace, risk) = q
                .map(|q| outlook(m, q))
                .unwrap_or_else(|| ("等待有效读数后自动预测".into(), String::new(), false));
            let area = rect(x - 8., sy + 44., w + 16., 35.);
            self.area = Area::ForecastSummary;
            if self.target(area, A::Page(Page::Forecast), "查看用量预测", false) {
                self.fill(area, 7., p.hover);
            }
            self.area = Area::Body(Page::Overview);
            self.icon(Icon::Trend, x, sy + 53., 17., p.teal);
            self.text(
                &n,
                rect(x + 25., sy + 43., w * 0.52 - 24., 36.),
                if n.chars().count() > 19 && w < 745. {
                    12
                } else {
                    14
                },
                true,
                p.fg,
                L,
            );
            self.text(
                &pace,
                rect(x + w * 0.52, sy + 43., w * 0.48, 36.),
                if pace.chars().count() > 20 && w < 745. {
                    11
                } else {
                    13
                },
                false,
                if risk { p.warn } else { p.muted },
                R,
            );
        }
        self.line(x, a, w);
        let section = a + 16. + stretch * 0.06;
        self.text(
            "今日用量",
            rect(x, section, w * 0.55, 29.),
            17,
            true,
            p.fg,
            L,
        );
        self.text(
            "本机合计 · 含未归属请求",
            rect(x + 87., section + 1., 196., 29.),
            12,
            false,
            p.soft,
            L,
        );
        let rect_detail = rect(x + w - 110., section, 114., 29.);
        let on = self.target(rect_detail, A::Date(today()), "查看今日用量明细", false);
        self.text(
            "查看明细",
            rect(x + w - 115., section, 96., 29.),
            13,
            false,
            if on { p.fg } else { p.muted },
            R,
        );
        self.icon(Icon::Right, x + w - 14., section + 7., 15., p.muted);
        let t = get_day(m, today());
        let values = if let Some(t) = t {
            [
                (
                    "总 Token",
                    brief(t.tokens),
                    format!("{} 次请求", commas(t.calls)),
                ),
                ("净用量", brief(t.net), format!("输出 {}", brief(t.output))),
                ("缓存命中率", ratio(t), format!("输入 {}", brief(t.input))),
                (
                    "API 等值",
                    price(t),
                    if t.unpriced > 0 {
                        format!("{} 笔待计价", commas(t.unpriced))
                    } else {
                        "按参考价估算".into()
                    },
                ),
            ]
        } else {
            ["总 Token", "净用量", "缓存命中率", "API 等值"]
                .map(|v| (v, "—".into(), "暂无记录".into()))
        };
        let size = if w > 725. { 25 } else { 22 };
        for (i, (label, value, foot)) in values.into_iter().enumerate() {
            let delta = w * 0.258;
            let tx = x + i as f32 * delta;
            let cell = delta - 12.;
            let yy = section + 40. + stretch * 0.05;
            self.text(label, rect(tx, yy, cell, 21.), 13, false, p.muted, L);
            self.text(
                &value,
                rect(tx, yy + 23., cell, 37.),
                if value.len() > 10 { size - 3 } else { size },
                true,
                p.fg,
                L,
            );
            self.text(&foot, rect(tx, yy + 64., cell, 22.), 12, false, p.soft, L);
        }
        self.line(x, b, w);
        self.chart(x, b + 17. + stretch * 0.05, w, h - b - 50. - stretch * 0.08);
    }
    fn chart(&mut self, x: f32, y: f32, w: f32, h: f32) {
        let (m, p) = (self.m, self.p);
        self.text("用量趋势", rect(x, y, 108., 30.), 17, true, p.fg, L);
        for (i, days) in [7, 14, 30].into_iter().enumerate() {
            self.pill(
                rect(x + w - 213. + 71. * i as f32, y, 69., 30.),
                A::Span(days),
                &format!("近 {days} 天"),
                m.span == days,
            );
        }
        for (i, t) in METRICS.into_iter().enumerate() {
            let r = rect(x + 96. + i as f32 * 76., y, 74., 30.);
            self.pill(r, A::Metric(i), t, m.metric == i);
        }
        let n = m.span;
        let left = x + 63.;
        let width = w - 64.;
        let top = y + 58.;
        let floor = y + h - 25.;
        let step = width / n as f32;
        let bh = (floor - top).clamp(80., 360.);
        let floor = top + bh;
        self.area = Area::Chart;
        let region = |i: usize| rect(left + i as f32 * step, top - 5., step, bh + 36.);
        if self.c.is_none() && self.accessible.is_none() {
            for i in 0..n {
                self.target(region(i), A::HoverBar(i), "查看明细", false);
            }
            return;
        }
        let days: Vec<_> = (0..n)
            .map(|i| {
                let date = chart_date(m, i);
                let totals = get_day(m, date);
                (date, totals, trend_value(m.metric, totals))
            })
            .collect();
        let peak = days.iter().filter_map(|(_, _, v)| *v).max();
        if m.metric == 2
            && peak.is_some()
            && days
                .iter()
                .any(|(_, t, _)| t.is_some_and(|v| v.unpriced > 0))
        {
            self.fill(rect(left, y + 41., 5., 5.), 2.5, p.warn);
            self.text(
                "含待计价请求，柱高仅表示已计价部分",
                rect(left + 10., y + 33., width - 10., 20.),
                11,
                false,
                p.muted,
                L,
            );
        }
        let ticks = if bh > 162. { 4 } else { 3 };
        let min_step = if m.metric == 2 { 10_000_000. } else { 1. };
        let ideal = (peak.unwrap_or(0) as f64 / f64::from(ticks)).max(min_step);
        let unit = 10_f64.powf(ideal.log10().floor());
        let scale = (ideal / unit * 2.).ceil() * 0.5 * unit * f64::from(ticks);
        let divisions = if peak.is_some_and(|v| v > 0) {
            ticks
        } else {
            0
        };
        for j in 0..=divisions {
            let f = j as f32 / ticks as f32;
            let ty = floor - bh * f;
            self.line(left, ty, width);
            if peak.is_none() {
                break;
            }
            let v = (f as f64 * scale).round() as i64;
            let label = if j == 0 {
                "0".into()
            } else if m.metric == 2 {
                if scale >= 10e9 {
                    format!("\x24{:.0}", v as f64 / 1e9)
                } else {
                    usd(v)
                }
            } else if scale >= 100000000. {
                compact_axis(v, 1e8, "亿")
            } else if scale >= 10000. {
                compact_axis(v, 1e4, "万")
            } else {
                v.to_string()
            };
            self.text(
                &label,
                rect(x - 5., ty - 11., 57., 22.),
                11,
                false,
                p.soft,
                R,
            );
        }
        let mut tooltip = None;
        for (i, &(date, totals, value)) in days.iter().enumerate() {
            let cx = left + step * (i as f32 + 0.5);
            let on = self.target(region(i), A::HoverBar(i), "查看明细", false);
            let bw = (step * 0.55).min(46.);
            let last = i + 1 == n;
            if let Some(v) = value {
                let height = ((v as f64 / scale) as f32 * bh).max(2.);
                self.fill(
                    rect(cx - bw * 0.5, floor - height, bw, height),
                    4.0_f32.min(height * 0.5),
                    if last || on { p.solid } else { p.bar },
                );
            }
            if m.metric == 2 && totals.is_some_and(|t| t.unpriced > 0) {
                self.fill(rect(cx - 2.5, floor - 5., 5., 5.), 2.5, p.warn);
            }
            if n <= 14 || i % 3 == 0 && i + 2 < n || last {
                let d = if last {
                    "今天".into()
                } else {
                    date.format("%-m/%-d").to_string()
                };
                self.text(
                    &d,
                    rect(cx - 26., floor + 6., 52., 23.),
                    11,
                    last,
                    if last { p.teal } else { p.soft },
                    C,
                );
            }
            if on {
                tooltip = Some((cx, date, totals));
            }
        }
        if let Some((cx, date, totals)) = tooltip {
            // Keep the whole tooltip clear of the final keyboard focus outline.
            let gap = step * 0.5 + 7.;
            let x0 = if cx + gap + 224. > x + w {
                cx - 224. - gap
            } else {
                cx + gap
            };
            let r = rect(x0, top + 3., 224., 67.);
            self.fill(r, 10., p.fg);
            self.text(
                &date.format("%-m 月 %-d 日").to_string(),
                rect(x0 + 14., top + 9., 196., 24.),
                12,
                false,
                p.bg,
                L,
            );
            let text = trend_text(m.metric, totals);
            self.text(
                &text,
                rect(x0 + 14., top + 33., 196., 26.),
                if text.chars().count() > 18 { 12 } else { 14 },
                true,
                p.bg,
                L,
            );
        } else if peak.is_none() {
            let message = if days.iter().any(|(_, t, _)| t.is_some()) {
                "全部请求待计价，可点击日期查看 Token"
            } else {
                "这段时间暂无记录"
            };
            self.text(message, rect(left, top, width, bh), 14, false, p.muted, C);
        }
    }
}

impl Ui<'_> {
    fn heading(&self, x: f32, y: f32, w: f32, title: &str, hint: &str) {
        self.text(title, rect(x, y, w, 42.), 26, true, self.p.fg, L);
        self.text(hint, rect(x, y + 46., w, 24.), 13, false, self.p.muted, L);
    }
    fn records(&mut self, x: f32, y: f32, w: f32) {
        let (p, m) = (self.p, self.m);
        let loc = &m.location;
        let cycles = loc.page == Page::Periods;
        let rows = if loc.monthly {
            &m.data.months
        } else {
            &m.data.days
        };
        let n = if cycles {
            m.data.periods.len()
        } else {
            rows.len()
        };
        if cycles {
            self.heading(
                x,
                y,
                w,
                "额度周期",
                "按重置时间和账号归组。仅含能对应窗口的请求，未归属的用量按套餐单列。",
            );
        } else {
            self.heading(
                x,
                y,
                w,
                "本机用量",
                "本机合计 · 含未归属请求 · 北京时间，点击某一行查看明细。",
            );
            for (i, label) in ["按日", "按月"].into_iter().enumerate() {
                self.pill(
                    rect(x + w - 213. + i as f32 * 65., y + 6., 62., 32.),
                    A::Tab(i),
                    label,
                    i == usize::from(loc.monthly),
                );
            }
        }
        if !cycles {
            self.pill(
                rect(x + w - 80., y + 6., 80., 32.),
                A::Page(Page::Sessions),
                "按会话",
                false,
            );
        }
        let start_y = y + 93.;
        let cols = if cycles {
            [0., 0.36, 0.5, 0.66, 0.82, 1.]
        } else {
            [0., 0.22, 0.37, 0.56, 0.78, 1.]
        };
        let headers = if cycles {
            ["重置时间 · 套餐", "周期", "请求数", "总 Token", "API 等值"]
        } else {
            ["日期", "请求数", "总 Token", "缓存命中率", "API 等值"]
        };
        let cell = |i: usize, top: f32, height: f32| {
            rect(
                x + cols[i] * w + 3.,
                top,
                (cols[i + 1] - cols[i]) * w - 14.,
                height,
            )
        };
        for (i, v) in headers.iter().enumerate() {
            self.text(
                v,
                cell(i, start_y, 30.),
                12,
                false,
                p.soft,
                if i == 0 { L } else { R },
            );
        }
        self.line(x, start_y + 35., w);
        let count = ((self.h - start_y - 114.) / 44.).floor().max(1.) as usize;
        let off = loc.offset.min(n.saturating_sub(count));
        let end = (off + count).min(n);
        for (i, idx) in (off..end).enumerate() {
            let ty = start_y + 37. + i as f32 * 44.;
            let r = rect(x - 8., ty + 2., w + 16., 40.);
            let vals = if cycles {
                let g = &m.data.periods[idx];
                let parts = g.key.split('|').collect::<Vec<_>>();
                let t = &g.totals;
                let reset = parts[2].parse::<i64>().unwrap_or(0);
                let identity = if parts[3].is_empty() {
                    "未归属"
                } else {
                    "已归属"
                };
                [
                    format!(
                        "{} · {} · {}",
                        stamp(reset * 1000, "%m/%d %H:%M"),
                        plan_name(parts[0]),
                        identity
                    ),
                    match parts[1] {
                        "10080" => "每周".into(),
                        "300" => "5 小时".into(),
                        "43200" => "30 天".into(),
                        n => format!("{n} 分钟"),
                    },
                    commas(t.calls),
                    brief(t.tokens),
                    price(t),
                ]
            } else {
                let a = if loc.monthly {
                    A::Month(idx)
                } else {
                    A::Day(idx)
                };
                if self.target(r, a, "查看用量", false) {
                    self.fill(r, 7., p.hover);
                }
                let day = &rows[idx];
                let t = &day.totals;
                [
                    day.day.clone(),
                    commas(t.calls),
                    brief(t.tokens),
                    ratio(t),
                    price(t),
                ]
            };
            for (j, val) in vals.iter().enumerate() {
                self.text(
                    val,
                    cell(j, ty, 44.),
                    if cycles && w < 740. { 12 } else { 14 },
                    j == 0 || (!cycles && j == 2),
                    if j == 0 || j == 2 { p.fg } else { p.muted },
                    if j == 0 { L } else { R },
                );
            }
            self.line(x, ty + 43., w);
        }
        if n == 0 {
            self.text(
                "暂无可核实的记录",
                rect(x, start_y + 74., w, 32.),
                15,
                false,
                p.muted,
                C,
            );
        }
        let by = self.h - 57.;
        self.text(
            &format!("共 {n} 条    ·    * 仅含已计价部分"),
            rect(x, by, w - 190., 32.),
            12,
            false,
            p.soft,
            L,
        );
        self.text(
            &format!("{} – {} / {}", if n == 0 { 0 } else { off + 1 }, end, n),
            rect(x + w - 190., by, 105., 32.),
            13,
            false,
            p.muted,
            R,
        );
        self.button(
            rect(x + w - 72., by, 32., 32.),
            A::Navigate(-(count as i32)),
            Icon::Left,
            "上一页",
            off > 0,
        );
        self.button(
            rect(x + w - 35., by, 32., 32.),
            A::Navigate((count as i32).min(n.saturating_sub(count + off) as i32)),
            Icon::Right,
            "下一页",
            end < n,
        );
    }
    fn pair(&self, x: f32, y: f32, w: f32, key: &str, value: &str, emphasis: bool) {
        self.text(key, rect(x, y, w * 0.45, 43.), 14, false, self.p.muted, L);
        self.text(
            value,
            rect(x + w * 0.4, y, w * 0.6, 43.),
            14,
            emphasis,
            self.p.fg,
            R,
        );
        self.line(x, y + 43., w)
    }
    fn detail(&mut self, x: f32, y: f32, w: f32) {
        let (m, p) = (self.m, self.p);
        let loc = &m.location;
        let s = m.data.snapshot.as_ref().unwrap();
        let cost = loc.page == Page::Cost;
        let selected = if cost {
            self.heading(
                x,
                y,
                w,
                "API 等值",
                "本机合计 · 含未归属请求。按本地参考价估算，实际费用以服务商账单为准。",
            );
            for (i, lab) in ["今天", "本月", "全部"].into_iter().enumerate() {
                self.pill(
                    rect(x + w - 188. + i as f32 * 64., y + 6., 60., 30.),
                    A::CostRange(i),
                    lab,
                    i == loc.cost_range,
                );
            }
            match loc.cost_range {
                0 => get_day(m, today()),
                1 => m
                    .data
                    .months
                    .iter()
                    .find(|d| d.day == today().format("%Y-%m").to_string())
                    .map(|v| &v.totals),
                _ => Some(&s.totals),
            }
        } else if loc.detail.is_empty() {
            self.heading(
                x,
                y,
                w,
                "本机用量合计",
                "全部可核实的历史用量 · 含未归属请求 · 已按响应编号去重",
            );
            Some(&s.totals)
        } else {
            self.heading(x, y, w, &loc.detail, "本机合计 · 含未归属请求 · 北京时间");
            let rows = if loc.monthly {
                &m.data.months
            } else {
                &m.data.days
            };
            rows.iter().find(|r| r.day == loc.detail).map(|v| &v.totals)
        };
        let Some(t) = selected.filter(|t| t.calls > 0) else {
            self.text(
                "这段时间暂无可核实记录",
                rect(x, y + 180., w, 36.),
                16,
                false,
                p.soft,
                C,
            );
            return;
        };
        let focus = if cost {
            price(t)
        } else {
            format!("{} Token", brief(t.tokens))
        };
        self.text(&focus, rect(x, y + 84., w, 62.), 36, true, p.fg, L);
        let descr = if cost {
            format!(
                "已计价 {} 笔    ·    待计价 {} 笔",
                commas(t.calls - t.unpriced),
                commas(t.unpriced)
            )
        } else {
            format!(
                "{} 次请求    ·    API 等值 {}    ·    待计价 {} 笔",
                commas(t.calls),
                price(t),
                commas(t.unpriced)
            )
        };
        self.text(&descr, rect(x, y + 148., w, 28.), 14, false, p.muted, L);
        let pairs = [
            ("输入合计", commas(t.input)),
            ("缓存读取", commas(t.cache)),
            ("非缓存输入", commas(t.uncached)),
            ("其中缓存写入", commas(t.write)),
            ("输出合计", commas(t.output)),
            ("其中推理", commas(t.reasoning)),
            ("净用量", commas(t.net)),
            ("缓存命中率", ratio(t)),
        ];
        for (i, (k, v)) in pairs.iter().enumerate() {
            let col = i / 4;
            let row = i % 4;
            self.pair(
                x + col as f32 * (w + 42.) * 0.5,
                y + 205. + row as f32 * 48.,
                (w - 42.) * 0.5,
                k,
                v,
                row == 0,
            );
        }
        self.text(
            &format!("总 Token   {}", commas(t.tokens)),
            rect(x, y + 414., w, 32.),
            15,
            true,
            p.fg,
            L,
        );
        self.text(
            "总量包含缓存读取，净用量已扣除缓存读取。推理已计入输出。",
            rect(x, y + 452., w, 28.),
            13,
            false,
            p.muted,
            L,
        );
        if cost || t.unpriced > 0 {
            let rule = match Cost::of(Some(t)) {
                Cost::Partial(_) => "* 仅含已计价部分。待计价请求仍计入 Token。",
                Cost::Pending => "全部请求待计价，仍计入 Token 总量。",
                _ => "根据每条请求的时间、模型和用量估算。",
            };
            self.text(
                &format!(
                    "参考价卡 {}   ·   {rule}",
                    s.rate_version.get(..10).unwrap_or("—")
                ),
                rect(x, y + 484., w, 28.),
                13,
                false,
                p.soft,
                L,
            );
        }
        if t.time_conflict > 0 || t.price_conflict > 0 {
            self.text(
                &format!(
                    "时间冲突 {} 笔 · 计价冲突 {} 笔。报价不一致的请求暂不计入金额。",
                    commas(t.time_conflict),
                    commas(t.price_conflict)
                ),
                rect(x, y + 514., w, 28.),
                13,
                false,
                p.warn,
                L,
            );
        }
    }
    fn settings(&mut self, x: f32, y: f32, w: f32) {
        let (p, m) = (self.p, self.m);
        self.heading(
            x,
            y,
            w,
            "偏好设置",
            "设置仅保存在本程序目录，切换后立即生效。",
        );
        let rows = [
            ("外观", "选择主窗口和悬浮窗的配色"),
            ("自动刷新", "定时核对本机日志，按 F5 可随时手动刷新"),
            ("关闭主窗口时", "收至托盘后可点击托盘图标重新打开"),
            ("在线查额", "仅通过官方 Codex 查询，约每 3 分钟核对一次"),
            (
                "完整复核",
                "从源日志重建统计。已移除日志的独有记录会被撤回。",
            ),
        ];
        let gap = ((self.h - y - 175.) / 5.).clamp(76., 99.);
        for (i, (title, small)) in rows.into_iter().enumerate() {
            let yy = y + 96. + i as f32 * gap;
            self.text(title, rect(x, yy, w, 26.), 15, true, p.fg, L);
            self.text(
                small,
                rect(x, yy + 27., w - 145., 24.),
                12,
                false,
                p.muted,
                L,
            );
            let r = |j: usize, n: usize, len: f32| {
                rect(x + w - (n - j) as f32 * len, yy + 8., len - 4., 34.)
            };
            match i {
                0 => {
                    self.pill(r(0, 2, 70.), A::SetTheme(false), "浅色", !m.dark);
                    self.pill(r(1, 2, 70.), A::SetTheme(true), "深色", m.dark);
                }
                1 => {
                    for (j, (v, t)) in [(0, "手动"), (3, "3 秒"), (10, "10 秒"), (30, "30 秒")]
                        .into_iter()
                        .enumerate()
                    {
                        self.pill(r(j, 4, 61.), A::Interval(v), t, v == m.interval);
                    }
                }
                2 => {
                    self.pill(r(0, 2, 77.), A::OnClose(false), "退出程序", !m.close_tray);
                    self.pill(r(1, 2, 77.), A::OnClose(true), "收至托盘", m.close_tray);
                }
                3 => {
                    if m.can_connect {
                        self.pill(
                            r(0, 1, 114.),
                            A::OnlineToggle,
                            if m.online.enabled {
                                "关闭在线查额"
                            } else {
                                "开启在线查额"
                            },
                            true,
                        );
                    } else {
                        self.text("仅本机", r(0, 1, 114.), 13, false, p.soft, C);
                    }
                }
                _ => {
                    if m.data.busy {
                        self.text("正在核对", r(0, 1, 114.), 13, false, p.soft, C)
                    } else {
                        self.pill(r(0, 1, 114.), A::Deep, "重新扫描", true)
                    }
                }
            }
            self.line(x, yy + gap - 19., w);
        }
        let bottom = y + 96. + gap * 5.;
        self.text(
            "Codex 用量助手   4.0  ·  Beta 2.1",
            rect(x, bottom, w - 180., 37.),
            13,
            false,
            p.soft,
            L,
        );
        self.pill(
            rect(x + w - 96., bottom, 96., 35.),
            A::Quit,
            "退出程序",
            false,
        );
    }
    fn status(&mut self, x: f32, y: f32, w: f32) {
        let (m, p) = (self.m, self.p);
        let d = &m.data;
        self.heading(x, y, w, "数据状态", &state_text(m));
        let msg = if let Some(e) = &d.error {
            e.as_str()
        } else if d.busy {
            "正在核对本机日志…"
        } else if d.cached {
            "显示已保存的快照"
        } else {
            "本机日志已更新"
        };
        self.text(
            msg,
            rect(x, y + 82., w - 105., 36.),
            15,
            true,
            if d.error.is_some() { p.warn } else { p.teal },
            L,
        );
        if !d.busy {
            self.pill(
                rect(x + w - 95., y + 82., 95., 34.),
                A::Refresh,
                "立即更新",
                true,
            );
        }
        if let Some(s) = &d.snapshot {
            let (c, t) = (&s.coverage, &s.totals);
            let rows = [
                ("本机核对时间", stamp(s.started_ms, "%Y-%m-%d  %H:%M:%S")),
                (
                    "最近完整读取",
                    if s.last_full_ms == 0 {
                        "分批建立，尚未完整复核".into()
                    } else {
                        stamp(s.last_full_ms, "%Y-%m-%d  %H:%M:%S")
                    },
                ),
                (
                    "来源文件",
                    format!(
                        "{} 份，{} 份压缩，{} 份尾行未完",
                        c.files, c.compressed, c.partial_files
                    ),
                ),
                (
                    "可确认请求",
                    format!("{} 笔，已合并 {} 份副本", commas(t.calls), t.mirrors),
                ),
                (
                    "本机请求归属",
                    format!(
                        "已识别 {} 个账号，{} 笔未归属，{} 笔归属冲突",
                        d.accounts.len(),
                        commas(t.unassigned),
                        commas(t.owner_conflict)
                    ),
                ),
                (
                    "排除记录",
                    format!(
                        "{} 笔计数冲突，{} 条缺编号，{} 条无效，{} 条过长",
                        t.disputed, c.missing_id, c.invalid, c.oversized
                    ),
                ),
                (
                    "额度记录",
                    format!(
                        "{} 条异常，{} 份文件仅有快照",
                        c.bad_meter, c.meter_only_files
                    ),
                ),
                (
                    "时间与计价",
                    format!(
                        "{} 笔时间冲突，{} 笔计价冲突",
                        commas(t.time_conflict),
                        commas(t.price_conflict)
                    ),
                ),
                (
                    "待计价请求",
                    format!("{} 笔，计入 Token 总量", commas(t.unpriced)),
                ),
            ];
            for (i, (k, v)) in rows.iter().enumerate() {
                self.pair(x, y + 126. + i as f32 * 43., w, k, v, false);
            }
            self.text(
                "本机合计包含未归属请求。在线额度仅对应当前核验的账号。",
                rect(x, y + 521., w, 27.),
                13,
                false,
                p.soft,
                L,
            );
        }
    }
}
const METRICS: [&str; 3] = ["总 Token", "净用量", "API 等值"];

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum Cost {
    Empty,
    Pending,
    Partial(i64),
    Priced(i64),
}
impl Cost {
    fn of(t: Option<&Totals>) -> Self {
        match t {
            Some(t) if t.calls > 0 && t.unpriced == 0 => Self::Priced(t.nano_usd),
            Some(t) if t.calls > t.unpriced => Self::Partial(t.nano_usd),
            Some(t) if t.calls > 0 => Self::Pending,
            _ => Self::Empty,
        }
    }
}
fn price(t: &Totals) -> String {
    match Cost::of(Some(t)) {
        Cost::Empty => "暂无记录".into(),
        Cost::Pending => "待计价".into(),
        Cost::Partial(n) => format!("{} *", usd(n)),
        Cost::Priced(n) => usd(n),
    }
}
fn trend_value(metric: usize, totals: Option<&Totals>) -> Option<i64> {
    let t = totals.filter(|t| t.calls > 0)?;
    match metric {
        0 => Some(t.tokens),
        1 => Some(t.net),
        _ => match Cost::of(Some(t)) {
            Cost::Priced(n) | Cost::Partial(n) => Some(n),
            Cost::Pending | Cost::Empty => None,
        },
    }
}
fn trend_text(metric: usize, totals: Option<&Totals>) -> String {
    if metric != 2 {
        return trend_value(metric, totals)
            .map(|n| format!("{} Token", brief(n)))
            .unwrap_or_else(|| "暂无记录".into());
    }
    let Some(t) = totals else {
        return "暂无记录".into();
    };
    match Cost::of(Some(t)) {
        Cost::Empty => "暂无记录".into(),
        Cost::Pending => format!("待计价 · {} Token", brief(t.tokens)),
        Cost::Partial(n) => format!("{} · {} 笔待计价", usd(n), brief(t.unpriced)),
        Cost::Priced(n) => usd(n),
    }
}

fn compact_axis(n: i64, unit: f64, suffix: &str) -> String {
    let s = format!("{:.2}", n as f64 / unit);
    format!("{} {suffix}", s.trim_end_matches('0').trim_end_matches('.'))
}
impl Model {
    pub fn clamp_rows(&mut self, h: f32) {
        if self.location.page == Page::Sessions {
            self.clamp_sessions(h);
            return;
        }
        let len = match self.location.page {
            Page::Records => {
                if self.location.monthly {
                    self.data.months.len()
                } else {
                    self.data.days.len()
                }
            }
            Page::Periods => self.data.periods.len(),
            _ => return,
        };
        let y = 58. + (h - 640.).clamp(0., 260.) * 0.12;
        let count = ((h - y - 207.) / 44.).floor().max(1.) as usize;
        self.location.offset = self.location.offset.min(len.saturating_sub(count));
    }
}

fn basis_line(b: &Option<codex_meter::predict::Basis>) -> String {
    match b {
        Some(b) => format!(
            "{} – {}    ·    {} 笔    ·    {:.1} 个百分点",
            stamp(b.start, "%m/%d %H:%M"),
            stamp(b.end, "%m/%d %H:%M"),
            commas(b.calls),
            b.points
        ),
        None => "暂无有效样本".into(),
    }
}
impl Ui<'_> {
    fn forecast_page(&mut self, x: f32, y: f32, w: f32) {
        let (m, p) = (self.m, self.p);
        self.heading(x, y, w, "用量预测", &state_text(m));
        if m.can_connect {
            let r = rect(x + w - 114., y + 5., 114., 34.);
            if m.online.busy {
                self.text("查询中…", r, 13, false, p.soft, C);
            } else if m.online.enabled {
                self.pill(r, A::CheckQuota, "重新查额", true);
            } else {
                self.pill(r, A::OnlineToggle, "开启在线查额", true);
            }
        }
        if !m.online.enabled || verified(m).is_none() {
            self.line(x, y + 97., w);
            self.text(
                if m.online.enabled {
                    "暂时无法预测"
                } else {
                    "开启在线查额后自动预测"
                },
                rect(x, y + 142., w, 40.),
                20,
                true,
                p.fg,
                L,
            );
            let lines = [
                "程序通过已安装的官方 Codex 读取登录状态和当前额度，不发送模型请求。",
                "预测只比较同一套餐、同一额度周期内的有效记录。",
                "查额失败或账号变化时，已保存的本机用量仍可查看。",
            ];
            for (i, line) in lines.iter().enumerate() {
                self.text(
                    line,
                    rect(x, y + 195. + i as f32 * 35., w, 32.),
                    14,
                    false,
                    p.muted,
                    L,
                );
            }
            return;
        }
        let Some(q) = latest(m) else {
            return;
        };
        for (i, l) in limits(m)
            .iter()
            .filter(|l| l.reset > Utc::now().timestamp())
            .take(2)
            .enumerate()
        {
            let r = rect(x + 145. * i as f32, y + 84., 140., 32.);
            self.pill(
                r,
                A::SelectLimit(l.minutes as usize),
                &format!("{} · {}", plan_name(&l.plan), quota_name(l)),
                l.minutes == q.minutes,
            );
        }
        self.text(
            &format!("{} 重置", stamp(q.reset * 1000, "%m/%d %H:%M")),
            rect(x + w - 198., y + 84., 198., 32.),
            13,
            false,
            p.muted,
            R,
        );
        let (n, rate, risk) = outlook(m, q);
        self.text(
            &n,
            rect(x, y + 135., w, 44.),
            if n.chars().count() > 24 { 17 } else { 24 },
            true,
            p.fg,
            L,
        );
        self.text(
            &rate,
            rect(x, y + 185., w, 27.),
            15,
            false,
            if risk { p.warn } else { p.muted },
            L,
        );
        let v = projection(m, q);
        let raw = limits(m)
            .iter()
            .find(|l| l.minutes == q.minutes)
            .unwrap_or(q);
        let effective = if raw.used != q.used {
            format!(
                "在线剩余 {}    ·    本机更新后 {}",
                percent(100. - raw.used),
                percent(100. - q.used)
            )
        } else {
            format!(
                "剩余 {}    ·    已用 {}",
                percent(100. - raw.used),
                percent(raw.used)
            )
        };
        self.pair(x, y + 227., w, "额度读数", &effective, true);
        self.pair(
            x,
            y + 271.,
            w,
            "余量样本",
            &v.map(|v| basis_line(&v.forecast.basis))
                .unwrap_or_else(|| "—".into()),
            false,
        );
        self.pair(
            x,
            y + 315.,
            w,
            "样本用量",
            &v.and_then(|v| v.forecast.basis.as_ref())
                .map(|b| format!("{} Token", commas(b.tokens)))
                .unwrap_or_else(|| "—".into()),
            false,
        );
        self.pair(
            x,
            y + 359.,
            w,
            "近期速度",
            &v.map(|v| basis_line(&v.forecast.pace_basis))
                .unwrap_or_else(|| "—".into()),
            false,
        );
        self.text(
            if v.is_some_and(|v| v.inferred) {
                "部分请求按套餐和重置时间匹配，其他设备、模型或速度变化会影响估算。"
            } else {
                "预测基于本机可核对的请求，其他设备或模型变化会影响估算。"
            },
            rect(x, y + 421., w, 23.),
            13,
            false,
            p.muted,
            L,
        );
        self.text(
            "剩余 Token 根据最近 15 个百分点内的用量估算，至少需 8 笔、2 分钟和 3 个百分点。",
            rect(x, y + 452., w, 23.),
            12,
            false,
            p.soft,
            L,
        );
        self.text(
            "耗尽时间取最近 15 分钟的变化，需覆盖 5 分钟且至少消耗 1 个百分点。",
            rect(x, y + 478., w, 23.),
            12,
            false,
            p.soft,
            L,
        );
        self.text(
            "每个窗口独立计算。任一窗口用尽都可能需要等待重置。",
            rect(x, y + 504., w, 23.),
            12,
            false,
            p.soft,
            L,
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use anyhow::Result;
    use codex_meter::{Engine, report::Day};
    use std::fs;
    fn populated() -> Result<Model> {
        let d = tempfile::tempdir()?;
        let home = d.path().join("fixture");
        fs::create_dir_all(home.join("sessions"))?;
        let s = Engine::open(&home, &d.path().join("empty.sqlite"))?.refresh(false)?;
        let data = Data {
            snapshot: Some(s),
            days: (0..40)
                .map(|i| Day {
                    day: (today() - Days::new(i)).to_string(),
                    totals: Default::default(),
                })
                .collect(),
            ..Default::default()
        };
        Ok(Model {
            data: Arc::new(data),
            ..Default::default()
        })
    }
    fn controls(m: &Model) -> Vec<Control> {
        accessibility(m, Kind::Main, 860., 640., false).0
    }
    fn labels(m: &Model, kind: Kind) -> String {
        let (w, h) = if kind == Kind::Main {
            (860., 640.)
        } else {
            (300., 138.)
        };
        accessibility(m, kind, w, h, false)
            .1
            .into_iter()
            .map(|(_, t)| t)
            .collect::<Vec<_>>()
            .join("\n")
    }
    #[test]
    fn keyboard_follows_the_control_not_a_shared_action_or_stale_index() -> Result<()> {
        let mut m = populated()?;
        m.can_connect = true;
        let validate = |m: &mut Model| validate_focus(m, Kind::Main, 860., 640.);
        let tab = |m: &mut Model| m.focus = focus(m, Kind::Main, 860., 640., false);
        for c in controls(&m).iter().filter(|c| c.enabled) {
            tab(&mut m);
            assert_eq!(m.focus, Some(c.id));
            assert_eq!(validate(&mut m), Some(c.action));
            if c.action == A::OnlineToggle {
                break;
            }
        }
        assert_eq!(validate(&mut m), Some(A::OnlineToggle));
        m.online.enabled = true;
        assert_eq!(validate(&mut m), None);
        assert_eq!(m.focus, None);
        assert_eq!(validate(&mut m), None);
        for page in [Page::Overview, Page::Records, Page::Status, Page::Settings] {
            m.action(A::Page(page));
            m.focus = None;
            let all = controls(&m);
            for (i, c) in all.iter().enumerate() {
                assert!(all[..i].iter().all(|other| other.id != c.id), "{c:?}");
                assert!(!c.name.is_empty());
                if !c.enabled {
                    continue;
                }
                tab(&mut m);
                assert_eq!(m.focus, Some(c.id));
                assert_eq!(validate(&mut m), Some(c.action));
                let r = c.rect;
                assert_eq!(
                    hit(
                        &m,
                        Kind::Main,
                        860.,
                        640.,
                        (r.left + r.right) * 0.5,
                        (r.top + r.bottom) * 0.5
                    ),
                    Hit::Button(c.action),
                    "{c:?}"
                );
            }
            m.focus = None;
            for c in all.iter().rev().filter(|c| c.enabled) {
                m.focus = focus(&m, Kind::Main, 860., 640., true);
                assert_eq!(m.focus, Some(c.id));
            }
        }
        m.focus = Some(
            controls(&m)
                .iter()
                .find(|c| c.action == A::Refresh)
                .unwrap()
                .id,
        );
        Arc::make_mut(&mut m.data).busy = true;
        assert_eq!(validate(&mut m), None);
        Arc::make_mut(&mut m.data).busy = false;
        assert_eq!(validate(&mut m), None);

        m.action(A::Page(Page::Records));
        m.focus = Some(
            controls(&m)
                .iter()
                .find(|c| c.action == A::Day(1) && !c.id.sidebar())
                .unwrap()
                .id,
        );
        Arc::make_mut(&mut m.data).days = m.data.days[1..].into();
        assert_eq!(validate(&mut m), Some(A::Day(0)));
        m.action(A::Scroll(-1));
        assert_eq!(validate(&mut m), None); // still in the sidebar, no longer in the list
        Ok(())
    }
    #[test]
    fn focus_is_visible_above_selected_background() -> Result<()> {
        use windows::Win32::System::Com::{
            COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize,
        };
        let mut m = populated()?;
        m.action(A::Page(Page::Settings));
        let c = controls(&m)
            .into_iter()
            .find(|c| c.action == A::SetTheme(true))
            .unwrap();
        assert!(c.selected);
        let d = tempfile::tempdir()?;
        let render = |m: &Model, name: &str| -> Result<Vec<u8>> {
            let path = d.path().join(name);
            crate::canvas::save_png(&path, 860, 640, 96., |canvas| {
                paint(canvas, m, Kind::Main, 860., 640., None, None, false)
            })?;
            Ok(fs::read(path)?)
        };
        unsafe {
            CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()?;
        }
        let before = render(&m, "selected.png");
        m.focus = Some(c.id);
        let after = render(&m, "focused.png");
        unsafe {
            CoUninitialize();
        }
        assert!(before? != after?);
        Ok(())
    }
    #[test]
    fn exhausted_window_blocks_mini_even_when_another_window_is_selected() -> Result<()> {
        let mut m = populated()?;
        let now = Utc::now().timestamp_millis();
        let reset = now / 1000 + 2700;
        let data = serde_json::json!({"accountHash":codex_meter::model::key("demo"),"planType":"plus",
          "rateLimits":{"primary":{"usedPercent":46,"windowDurationMins":10080,"resetsAt":reset + 5400},
          "secondary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":reset}}});
        m.online.live = Some(Arc::new(crate::quota::parse(&data, now).unwrap()));
        m.online.enabled = true;
        m.action(A::SelectLimit(10080));
        assert_eq!(latest(&m).unwrap().minutes, 10080);
        let mini = labels(&m, Kind::Mini);
        assert!(mini.contains("5 小时额度已用尽"));
        assert!(mini.contains(&format!("{} 重置", stamp(reset * 1000, "%m/%d %H:%M"))));
        assert!(!mini.contains("54%") && !mini.contains("预计可用"));
        assert!(labels(&m, Kind::Main).contains("5 小时额度已用尽"));
        let live = Arc::make_mut(m.online.live.as_mut().unwrap());
        live.limits.truncate(1);
        live.partial = true;
        for k in [Kind::Mini, Kind::Main] {
            let text = labels(&m, k);
            assert!(text.contains("54%") && text.contains("部分窗口资料不全"));
            assert!(!text.contains("预计可用") && !text.contains("预计还能用"));
        }
        Arc::make_mut(m.online.live.as_mut().unwrap()).restricted = true;
        assert!(labels(&m, Kind::Mini).contains("账号受限"));
        Ok(())
    }
    #[test]
    fn price_states_reach_chart_tooltip_and_day_details() -> Result<()> {
        let mut m = populated()?;
        m.metric = 2;
        assert!(labels(&m, Kind::Main).contains("这段时间暂无记录"));
        let t = Totals {
            calls: 1,
            unpriced: 1,
            tokens: 100,
            input: 90,
            output: 10,
            unassigned: 1,
            time_conflict: 1,
            price_conflict: 1,
            ..Default::default()
        };
        let d = Arc::make_mut(&mut m.data);
        d.days = vec![Day {
            day: today().to_string(),
            totals: t.clone(),
        }]
        .into();
        d.snapshot.as_mut().unwrap().totals = t.clone();
        let empty = labels(&m, Kind::Main);
        assert!(empty.contains("全部请求待计价") && !empty.contains("$0.00"));
        let bar = controls(&m)
            .into_iter()
            .find(|c| c.action == A::HoverBar(6))
            .unwrap();
        assert_eq!(bar.value, "待计价 · 100 Token");
        m.focus = Some(bar.id);
        assert!(labels(&m, Kind::Main).contains("待计价 · 100 Token"));
        m.action(A::Span(14));
        assert_eq!(
            validate_focus(&mut m, Kind::Main, 860., 640.),
            Some(A::HoverBar(13))
        );
        m.action(A::HoverBar(13));
        let detail = labels(&m, Kind::Main);
        assert!(detail.contains("100 Token") && detail.contains("API 等值 待计价"));
        assert!(detail.contains("时间冲突 1 笔") && detail.contains("计价冲突 1 笔"));
        m.action(A::Page(Page::Status));
        let status = labels(&m, Kind::Main);
        assert!(
            status.contains("1 笔未归属")
                && status.contains("1 笔时间冲突")
                && status.contains("1 笔计价冲突")
        );
        let partial = Totals {
            calls: 2,
            nano_usd: 2_400_000_000,
            ..t
        };
        assert_eq!(trend_value(2, Some(&partial)), Some(2_400_000_000));
        assert_eq!(trend_text(2, Some(&partial)), "$2.40 · 1 笔待计价");
        assert_eq!(price(&partial), "$2.40 *");
        let full = Totals {
            unpriced: 0,
            ..partial
        };
        assert_eq!(trend_text(2, Some(&full)), "$2.40");
        assert_eq!(usd(1), "<$0.01");
        assert_eq!(trend_text(2, None), "暂无记录");
        Ok(())
    }
    #[test]
    fn controls_share_hit_regions_across_widths() -> Result<()> {
        let mut m = populated()?;
        for w in [860., 950., 1120., 1480.] {
            for compact in [false, true] {
                m.compact = compact;
                let h = 760.;
                let get = |x, y| hit(&m, Kind::Main, w, h, x, y);
                assert_eq!(get(25., 26.), Hit::Button(A::TogglePanel));
                assert_eq!(get(23., 120.), Hit::Button(A::Page(Page::Records)));
                assert_eq!(get(w - 22., 25.), Hit::Button(A::Close));
                assert_eq!(get(w - 168., 21.), Hit::Button(A::Mini));
                assert_eq!(get(w - 236., 20.), Hit::Button(A::Refresh));
                assert_eq!(get(w / 2. - 64., 19.), Hit::Drag);
                let bars = (0..w as i32)
                    .filter_map(|x| match get(x as f32, 573.) {
                        Hit::Button(A::HoverBar(n)) => Some(n),
                        _ => None,
                    })
                    .collect::<std::collections::BTreeSet<_>>();
                assert_eq!(bars.len(), 7);
            }
        }
        Ok(())
    }
    #[test]
    fn both_limits_and_clock_safety() -> Result<()> {
        let mut m = populated()?;
        let now = Utc::now().timestamp_millis();
        let limit = |minutes, used| Limit {
            ts: now - 5000,
            reset: now / 1000 + 9000,
            minutes,
            used,
            ..Default::default()
        };
        let s = Arc::make_mut(&mut m.data).snapshot.as_mut().unwrap();
        s.last_observed = vec![limit(300, 20.), limit(10080, 44.)];
        assert_eq!(latest(&m).unwrap().minutes, 10080);
        Arc::make_mut(&mut m.data)
            .snapshot
            .as_mut()
            .unwrap()
            .last_observed[0]
            .used = 100.;
        assert_eq!(latest(&m).unwrap().minutes, 300);
        m.action(A::SelectLimit(10080));
        assert_eq!(latest(&m).unwrap().minutes, 10080);
        let s = Arc::make_mut(&mut m.data).snapshot.as_mut().unwrap();
        s.ambiguous_meter = true;
        s.last_observed.remove(0);
        assert_eq!(latest(&m).unwrap().minutes, 10080);
        assert!(labels(&m, Kind::Main).contains("部分本机额度读数冲突"));
        let s = Arc::make_mut(&mut m.data).snapshot.as_mut().unwrap();
        s.ambiguous_meter = false;
        s.last_observed.insert(0, limit(300, 100.));
        s.last_observed[1].reset = now / 1000;
        assert_eq!(latest(&m).unwrap().minutes, 300);
        Arc::make_mut(&mut m.data)
            .snapshot
            .as_mut()
            .unwrap()
            .clock_regressed = true;
        assert!(latest(&m).is_none());
        Ok(())
    }
    #[test]
    fn paging_back_forward_and_settings() -> Result<()> {
        let mut m = populated()?;
        m.action(A::Page(Page::Records));
        m.action(A::Navigate(150));
        m.clamp_rows(760.);
        assert_eq!(m.location.offset, 30);
        m.action(A::Scroll(1));
        assert_eq!(m.location.offset, 29);
        m.action(A::Day(32));
        let found = m.location.detail.clone();
        m.action(A::Back);
        assert_eq!(m.location.offset, 29);
        m.action(A::Forward);
        assert_eq!(m.location.detail, found);
        m.action(A::Page(Page::Settings));
        m.action(A::OnClose(true));
        m.action(A::SetTheme(false));
        assert!(m.close_tray && !m.dark);
        m.action(A::OnClose(false));
        assert!(!m.close_tray && !m.dark);
        m.focus = focus(&m, Kind::Main, 1120., 760., false);
        assert_eq!(
            validate_focus(&mut m, Kind::Main, 1120., 760.),
            Some(A::TogglePanel)
        );
        assert_eq!(
            hit(&m, Kind::Mini, 300., 138., 247., 19.),
            Hit::Button(A::Show)
        );
        assert_eq!(
            hit(&m, Kind::Mini, 300., 138., 280., 19.),
            Hit::Button(A::Tray)
        );
        Ok(())
    }
    #[test]
    fn missing_price_does_not_show_free() {
        assert_eq!(
            price(&Totals {
                calls: 1,
                unpriced: 1,
                ..Default::default()
            }),
            "待计价"
        );
        assert_eq!(usd(199_995_000_000), "$200.00");
        assert_eq!(ratio(&Totals::default()), "—");
    }
    #[test]
    fn online_never_falls_back_to_another_accounts_cached_balance() -> Result<()> {
        let mut m = populated()?;
        let now = Utc::now().timestamp_millis();
        let limit = Limit {
            ts: now - 500,
            reset: now / 1000 + 60,
            minutes: 300,
            plan: "plus".into(),
            used: 15.,
            account: "historical".into(),
        };
        Arc::make_mut(&mut m.data)
            .snapshot
            .as_mut()
            .unwrap()
            .last_observed = vec![limit.clone()];
        assert!(latest(&m).is_some());
        m.online.enabled = true;
        m.online.fault = Some(crate::transport::Fault::LoggedOut);
        assert!(latest(&m).is_none());
        m.online.fault = None;
        let current = Limit {
            ts: now - 250,
            used: 32.,
            account: "online-account".into(),
            ..limit
        };
        let p = codex_meter::projection::Projection {
            official: current.clone(),
            effective: Limit {
                used: 35.,
                ..current.clone()
            },
            forecast: Default::default(),
            inferred: true,
            calculated: now,
        };
        Arc::make_mut(&mut m.data).projections.push(p);
        m.online.live = Some(Arc::new(crate::quota::Live {
            ts: current.ts,
            owner: current.account.clone(),
            limits: vec![current.clone()],
            restricted: false,
            partial: false,
            identified: true,
        }));
        assert_eq!(latest(&m).unwrap().used, 35.);
        m.online.epoch += 1;
        assert_eq!(latest(&m).unwrap().used, 32.);
        assert!(projection(&m, &current).is_none());
        Arc::make_mut(&mut m.data)
            .snapshot
            .as_mut()
            .unwrap()
            .last_observed[0]
            .ts = now - 30;
        Arc::make_mut(&mut m.data)
            .snapshot
            .as_mut()
            .unwrap()
            .committed_ms = now;
        assert!(latest(&m).is_none());
        Ok(())
    }
}
