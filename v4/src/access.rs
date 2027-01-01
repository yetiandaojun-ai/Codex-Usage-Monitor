//! MSAA for the custom Direct2D client. The UI thread only builds this view
//! after WM_GETOBJECT. Children are MSAA simple elements (1-based child IDs).
//! A COM caller never receives the model, a renderer, or a window-state pointer.
use crate::{
    canvas::Rect,
    ui::{self, Action, ControlId, Kind, Model},
};
use std::{
    cell::{Cell, RefCell},
    rc::Rc,
};
use windows::{
    Win32::{
        Foundation::*,
        Graphics::Gdi::{ClientToScreen, ScreenToClient},
        System::{
            Com::*,
            Ole::{DispGetIDsOfNames, DispInvoke, IOleWindow, IOleWindow_Impl, LoadRegTypeLib},
            Variant::{VARIANT, VT_I4},
        },
        UI::{
            Accessibility::*,
            Controls::{STATE_SYSTEM_FOCUSABLE, STATE_SYSTEM_OFFSCREEN, STATE_SYSTEM_UNAVAILABLE},
            Input::KeyboardAndMouse::GetFocus,
            WindowsAndMessaging::*,
        },
    },
    core::{BOOL, BSTR, Error, GUID, IUnknownImpl, Interface, PCWSTR, Result, implement},
};

pub const COMMAND: u32 = WM_APP + 24;

struct Node {
    name: String,
    value: String,
    role: u32,
    state: u32,
    bounds: RECT,
    target: Option<(ControlId, Action)>,
}

impl Node {
    fn enabled_target(&self) -> Option<(ControlId, Action)> {
        self.target
            .filter(|_| self.state & STATE_SYSTEM_UNAVAILABLE.0 == 0)
    }
}

struct Tree {
    nodes: Vec<Node>, // [0] = CHILDID_SELF
    focus: Option<usize>,
}

fn role(id: ControlId, action: Action) -> u32 {
    match action {
        Action::Page(_) if id.sidebar() => ROLE_SYSTEM_PAGETAB,
        Action::Tab(_) => ROLE_SYSTEM_PAGETAB,
        Action::SetTheme(_)
        | Action::OnClose(_)
        | Action::Interval(_)
        | Action::Span(_)
        | Action::Metric(_)
        | Action::SelectLimit(_)
        | Action::CostRange(_) => ROLE_SYSTEM_RADIOBUTTON,
        Action::OnlineToggle => ROLE_SYSTEM_CHECKBUTTON,
        _ => ROLE_SYSTEM_PUSHBUTTON,
    }
}

fn pixels(r: Rect, scale: f32, area: RECT) -> RECT {
    // The UI hit test uses half-open intervals. The first pixel inside each
    // edge (and the first outside the opposite edge) is its ceiling.
    RECT {
        left: ((r.left * scale).ceil() as i32).clamp(0, area.right),
        top: ((r.top * scale).ceil() as i32).clamp(0, area.bottom),
        right: ((r.right * scale).ceil() as i32).clamp(0, area.right),
        bottom: ((r.bottom * scale).ceil() as i32).clamp(0, area.bottom),
    }
}

fn contains(r: RECT, p: POINT) -> bool {
    (r.left..r.right).contains(&p.x) && (r.top..r.bottom).contains(&p.y)
}

impl Tree {
    fn build(
        m: &Model,
        kind: Kind,
        w: f32,
        h: f32,
        scale: f32,
        maximized: bool,
        focused: bool,
    ) -> Self {
        let area = RECT {
            right: (w * scale).round().max(0.) as i32,
            bottom: (h * scale).round().max(0.) as i32,
            ..Default::default()
        };
        let mut nodes = vec![Node {
            name: match kind {
                Kind::Main => "Codex 用量助手",
                Kind::Mini => "Codex 用量助手 · 迷你悬浮窗",
            }
            .into(),
            value: String::new(),
            role: ROLE_SYSTEM_CLIENT,
            state: STATE_SYSTEM_FOCUSABLE.0,
            bounds: area,
            target: None,
        }];
        if area.right == 0 || area.bottom == 0 {
            nodes[0].state = STATE_SYSTEM_OFFSCREEN.0;
            return Self { nodes, focus: None };
        }
        let (controls, text) = ui::accessibility(m, kind, w, h, maximized);
        let mut focus = focused.then_some(0);
        for c in controls {
            let bounds = pixels(c.rect, scale, area);
            if bounds.left >= bounds.right || bounds.top >= bounds.bottom {
                continue;
            }
            let role = role(c.id, c.action);
            let mut state = if c.enabled {
                STATE_SYSTEM_FOCUSABLE.0
            } else {
                STATE_SYSTEM_UNAVAILABLE.0
            };
            state |= match role {
                ROLE_SYSTEM_PAGETAB => {
                    STATE_SYSTEM_SELECTABLE | if c.selected { STATE_SYSTEM_SELECTED } else { 0 }
                }
                ROLE_SYSTEM_RADIOBUTTON if c.selected => STATE_SYSTEM_CHECKED,
                ROLE_SYSTEM_CHECKBUTTON if m.online.enabled => STATE_SYSTEM_CHECKED,
                ROLE_SYSTEM_PUSHBUTTON if c.selected => STATE_SYSTEM_SELECTED,
                _ => 0,
            };
            if focused && c.enabled && c.focused {
                focus = Some(nodes.len());
            }
            nodes.push(Node {
                name: c.name,
                value: c.value,
                role,
                state,
                bounds,
                target: Some((c.id, c.action)),
            });
        }
        if let Some(index) = focus {
            nodes[index].state |= STATE_SYSTEM_FOCUSED;
        }
        let first_text = nodes.len();
        for (r, name) in text {
            let label = name.trim();
            let bounds = pixels(r, scale, area);
            if label.is_empty() || bounds.left >= bounds.right || bounds.top >= bounds.bottom {
                continue;
            }
            // Exclude duplicate button captions but preserve extra information
            // drawn over a row, e.g. an amount not in the button's name.
            if nodes[1..first_text].iter().any(|n| {
                bounds.left >= n.bounds.left
                    && bounds.right <= n.bounds.right
                    && bounds.top >= n.bounds.top
                    && bounds.bottom <= n.bounds.bottom
                    && (n.name.contains(label) || n.value.contains(label))
            }) {
                continue;
            }
            nodes.push(Node {
                name,
                value: String::new(),
                role: ROLE_SYSTEM_STATICTEXT,
                state: STATE_SYSTEM_READONLY,
                bounds,
                target: None,
            });
        }
        // The compact window is itself a reading. Make its text available
        // together to readers which initially announce just the client.
        if kind == Kind::Mini {
            nodes[0].value = nodes[first_text..]
                .iter()
                .map(|n| n.name.as_str())
                .collect::<Vec<_>>()
                .join("，");
        }
        Self { nodes, focus }
    }

    fn child(&self, child: &VARIANT) -> Result<usize> {
        if child.vt() != VT_I4 {
            return Err(E_INVALIDARG.into());
        }
        let index = i32::try_from(child)? as usize;
        if index < self.nodes.len() {
            Ok(index)
        } else {
            Err(E_INVALIDARG.into())
        }
    }

    fn hit(&self, point: POINT) -> Option<usize> {
        if !contains(self.nodes[0].bounds, point) {
            return None;
        }
        let mut found = 0;
        for (i, node) in self.nodes.iter().enumerate().skip(1) {
            if contains(node.bounds, point) && (node.target.is_some() || found == 0) {
                found = i;
            }
        }
        Some(found)
    }

    fn same_targets(&self, other: &Self) -> bool {
        self.nodes
            .iter()
            .filter_map(|n| n.target)
            .eq(other.nodes.iter().filter_map(|n| n.target))
    }
}

// The application has exactly one visible client at a time. COM is initialized
// STA. Disable the default agile marshaler so calls use that same apartment.
#[implement(IAccessible, IOleWindow, Agile = false)]
struct Client {
    hwnd: HWND,
    generation: usize,
}

struct Published {
    hwnd: HWND,
    generation: usize,
    provider: IAccessible,
    tree: Rc<Tree>,
}

thread_local! {
    static CURRENT: RefCell<Option<Published>> = const {RefCell::new(None)};
    static NEXT: Cell<usize> = const {Cell::new(0)};
}

pub fn active(h: HWND) -> bool {
    CURRENT.with_borrow(|slot| slot.as_ref().is_some_and(|s| s.hwnd == h))
}

pub fn destroy(h: HWND) {
    CURRENT.with_borrow_mut(|slot| {
        slot.take_if(|s| s.hwnd == h);
    });
}

pub fn get_object(h: HWND, w: WPARAM, l: LPARAM, prepare: impl FnOnce()) -> Option<LRESULT> {
    // lParam may be zero-extended (e.g. a 32-bit client on 64-bit Windows).
    if l.0 as i32 != OBJID_CLIENT.0 {
        return None;
    }
    if !active(h) {
        prepare();
    }
    let obj = CURRENT.with_borrow(|slot| {
        slot.as_ref()
            .filter(|s| s.hwnd == h)
            .map(|s| s.provider.clone())
    })?;
    Some(unsafe { LresultFromObject(&IAccessible::IID, w, &obj) })
}

pub fn notify_focus(h: HWND) {
    unsafe { NotifyWinEvent(EVENT_OBJECT_FOCUS, h, OBJID_CLIENT.0, 0) }
}

fn publish(hwnd: HWND, tree: Rc<Tree>) -> Option<Rc<Tree>> {
    CURRENT.with_borrow_mut(|slot| {
        if let Some(s) = slot
            && s.hwnd == hwnd
            && s.tree.same_targets(&tree)
        {
            return Some(std::mem::replace(&mut s.tree, tree));
        }
        // Never reuse a stale child ID for a different command. A retained
        // interface is disconnected when the actionable children change.
        let generation = NEXT.get().wrapping_add(1).max(1);
        NEXT.set(generation);
        slot.replace(Published {
            hwnd,
            generation,
            tree,
            provider: Client { hwnd, generation }.into(),
        })
        .filter(|s| s.hwnd == hwnd)
        .map(|s| s.tree)
    })
}

pub fn update(
    hwnd: HWND,
    m: &Model,
    kind: Kind,
    width: f32,
    height: f32,
    scale: f32,
    maximized: bool,
) {
    // A minimized HWND may retain its previous client rectangle.
    let (width, height) = if unsafe { IsIconic(hwnd).as_bool() } {
        (0., 0.)
    } else {
        (width, height)
    };
    let tree = Rc::new(Tree::build(
        m,
        kind,
        width,
        height,
        scale,
        maximized,
        unsafe { GetFocus() == hwnd },
    ));
    let Some(old) = publish(hwnd, tree.clone()) else {
        return;
    };
    // Notify only after releasing RefCell borrows. A WinEvent hook can
    // synchronously request the new tree while handling the notification.
    let notify = |event, i: usize| unsafe { NotifyWinEvent(event, hwnd, OBJID_CLIENT.0, i as i32) };
    let reorder = old.nodes.len() != tree.nodes.len() || !old.same_targets(&tree);
    if reorder {
        notify(EVENT_OBJECT_REORDER, 0);
    } else {
        for (i, (a, b)) in old.nodes.iter().zip(&tree.nodes).enumerate() {
            if a.name != b.name {
                notify(EVENT_OBJECT_NAMECHANGE, i);
            }
            if a.value != b.value {
                notify(EVENT_OBJECT_VALUECHANGE, i);
            }
            if a.state != b.state {
                notify(EVENT_OBJECT_STATECHANGE, i);
                if b.state & !a.state & STATE_SYSTEM_SELECTED != 0 {
                    notify(EVENT_OBJECT_SELECTION, i);
                }
            }
        }
        if old.nodes[0].bounds != tree.nodes[0].bounds {
            notify(EVENT_OBJECT_LOCATIONCHANGE, 0);
        }
    }
    if (reorder || old.focus != tree.focus)
        && let Some(i) = tree.focus
    {
        notify(EVENT_OBJECT_FOCUS, i);
    }
}

// Pass two integers to the queue, never a raw pointer. Recheck both the
// generation and the enabled state at dispatch time.
pub fn command(h: HWND, w: WPARAM, l: LPARAM) -> Option<(ControlId, Action, bool)> {
    CURRENT.with_borrow(|slot| {
        let s = slot
            .as_ref()
            .filter(|s| s.hwnd == h && s.generation == w.0)?;
        let (id, action) = s.tree.nodes.get(l.0.unsigned_abs())?.enabled_target()?;
        Some((id, action, l.0 > 0))
    })
}

impl Client {
    fn tree(&self) -> Result<Rc<Tree>> {
        CURRENT.with_borrow(|slot| {
            slot.as_ref()
                .filter(|s| s.hwnd == self.hwnd && s.generation == self.generation)
                .map(|s| s.tree.clone())
                .ok_or_else(|| CO_E_OBJNOTCONNECTED.into())
        })
    }

    fn read<T>(&self, child: &VARIANT, f: impl FnOnce(&Node) -> T) -> Result<T> {
        let tree = self.tree()?;
        Ok(f(&tree.nodes[tree.child(child)?]))
    }

    fn post(&self, child: &VARIANT, invoke: bool) -> Result<()> {
        let tree = self.tree()?;
        let i = tree.child(child)?;
        if tree.nodes[i].enabled_target().is_none() {
            return Err(DISP_E_MEMBERNOTFOUND.into());
        }
        let arg = if invoke { i as isize } else { -(i as isize) };
        unsafe {
            PostMessageW(
                Some(self.hwnd),
                COMMAND,
                WPARAM(self.generation),
                LPARAM(arg),
            )
        }
    }
}

impl IOleWindow_Impl for Client_Impl {
    fn GetWindow(&self) -> Result<HWND> {
        self.tree()?;
        Ok(self.hwnd)
    }

    fn ContextSensitiveHelp(&self, _: BOOL) -> Result<()> {
        Err(E_NOTIMPL.into())
    }
}

impl IAccessible_Impl for Client_Impl {
    fn accParent(&self) -> Result<IDispatch> {
        self.tree()?;
        let mut parent: Option<IAccessible> = None;
        unsafe {
            AccessibleObjectFromWindow(
                self.hwnd,
                OBJID_WINDOW.0 as u32,
                &IAccessible::IID,
                (&raw mut parent).cast(),
            )?;
        }
        parent.ok_or(E_FAIL)?.cast()
    }

    fn accChildCount(&self) -> Result<i32> {
        Ok((self.tree()?.nodes.len() - 1) as i32)
    }

    fn get_accChild(&self, child: &VARIANT) -> Result<IDispatch> {
        self.tree()?.child(child)?;
        // MSAA specifies S_FALSE for a simple element with no own IDispatch.
        Err(Error::from_hresult(S_FALSE))
    }

    fn get_accName(&self, child: &VARIANT) -> Result<BSTR> {
        self.read(child, |n| BSTR::from(n.name.as_str()))
    }

    fn get_accValue(&self, child: &VARIANT) -> Result<BSTR> {
        self.read(child, |n| BSTR::from(n.value.as_str()))
    }

    fn get_accRole(&self, child: &VARIANT) -> Result<VARIANT> {
        self.read(child, |n| VARIANT::from(n.role as i32))
    }

    fn get_accState(&self, child: &VARIANT) -> Result<VARIANT> {
        self.read(child, |n| VARIANT::from(n.state as i32))
    }

    fn accFocus(&self) -> Result<VARIANT> {
        Ok(self
            .tree()?
            .focus
            .map(|i| VARIANT::from(i as i32))
            .unwrap_or_default())
    }

    fn accSelection(&self) -> Result<VARIANT> {
        let tree = self.tree()?;
        let selected = tree
            .nodes
            .iter()
            .position(|n| n.state & STATE_SYSTEM_SELECTED != 0);
        Ok(selected
            .map(|i| VARIANT::from(i as i32))
            .unwrap_or_default())
    }

    fn get_accDefaultAction(&self, child: &VARIANT) -> Result<BSTR> {
        self.read(child, |n| {
            BSTR::from(match n.role {
                ROLE_SYSTEM_PAGETAB | ROLE_SYSTEM_RADIOBUTTON => "选择",
                ROLE_SYSTEM_CHECKBUTTON => "切换",
                ROLE_SYSTEM_PUSHBUTTON => "按下",
                _ => "",
            })
        })
    }

    fn accDoDefaultAction(&self, child: &VARIANT) -> Result<()> {
        self.post(child, true)
    }

    fn accSelect(&self, flags: i32, child: &VARIANT) -> Result<()> {
        let flags = flags as u32;
        if flags == 0 || flags & !(SELFLAG_TAKEFOCUS | SELFLAG_TAKESELECTION) != 0 {
            return Err(E_INVALIDARG.into());
        }
        if flags & SELFLAG_TAKESELECTION != 0 {
            if !self.read(child, |n| {
                matches!(n.role, ROLE_SYSTEM_PAGETAB | ROLE_SYSTEM_RADIOBUTTON)
            })? {
                return Err(E_INVALIDARG.into());
            }
            self.post(child, true)?;
        }
        if flags & SELFLAG_TAKEFOCUS != 0 {
            self.post(child, false)?;
        }
        Ok(())
    }

    fn accLocation(
        &self,
        left: *mut i32,
        top: *mut i32,
        width: *mut i32,
        height: *mut i32,
        child: &VARIANT,
    ) -> Result<()> {
        if left.is_null() || top.is_null() || width.is_null() || height.is_null() {
            return Err(E_POINTER.into());
        }
        let r = self.read(child, |n| n.bounds)?;
        let mut origin = POINT {
            x: r.left,
            y: r.top,
        };
        // Query the live origin: a move on the same monitor need not trigger
        // a relayout. Client coordinates were already scaled to device pixels.
        unsafe {
            ClientToScreen(self.hwnd, &mut origin).ok()?;
            left.write(origin.x);
            top.write(origin.y);
            width.write(r.right - r.left);
            height.write(r.bottom - r.top);
        }
        Ok(())
    }

    fn accHitTest(&self, x: i32, y: i32) -> Result<VARIANT> {
        let tree = self.tree()?;
        let mut point = POINT { x, y };
        unsafe { ScreenToClient(self.hwnd, &mut point).ok()? };
        Ok(tree
            .hit(point)
            .map(|i| VARIANT::from(i as i32))
            .unwrap_or_default())
    }

    fn accNavigate(&self, direction: i32, child: &VARIANT) -> Result<VARIANT> {
        let tree = self.tree()?;
        let i = tree.child(child)?;
        let last = tree.nodes.len() - 1;
        let next = match direction as u32 {
            NAVDIR_FIRSTCHILD if i == 0 && last > 0 => 1,
            NAVDIR_LASTCHILD if i == 0 && last > 0 => last,
            NAVDIR_NEXT if i > 0 && i < last => i + 1,
            NAVDIR_PREVIOUS if i > 1 => i - 1,
            _ => return Ok(VARIANT::default()),
        };
        Ok(VARIANT::from(next as i32))
    }

    fn get_accKeyboardShortcut(&self, child: &VARIANT) -> Result<BSTR> {
        self.read(child, |n| {
            BSTR::from(match n.target.map(|(_, a)| a) {
                Some(Action::Refresh) => "F5",
                Some(Action::Close) => "Alt+F4",
                _ => "",
            })
        })
    }
    fn get_accDescription(&self, child: &VARIANT) -> Result<BSTR> {
        self.read(child, |_| BSTR::new())
    }
    fn get_accHelp(&self, _: &VARIANT) -> Result<BSTR> {
        Err(E_NOTIMPL.into())
    }
    fn get_accHelpTopic(&self, _: *mut BSTR, _: &VARIANT) -> Result<i32> {
        Err(E_NOTIMPL.into())
    }
    fn put_accName(&self, _: &VARIANT, _: &BSTR) -> Result<()> {
        Err(E_NOTIMPL.into())
    }
    fn put_accValue(&self, _: &VARIANT, _: &BSTR) -> Result<()> {
        Err(E_NOTIMPL.into())
    }
}

// Late-bound automation clients use the system IAccessible type library.
impl IDispatch_Impl for Client_Impl {
    fn GetTypeInfoCount(&self) -> Result<u32> {
        Ok(1)
    }

    fn GetTypeInfo(&self, index: u32, _: u32) -> Result<ITypeInfo> {
        if index != 0 {
            return Err(DISP_E_BADINDEX.into());
        }
        unsafe {
            LoadRegTypeLib(&LIBID_Accessibility, 1, 1, 0)?.GetTypeInfoOfGuid(&IAccessible::IID)
        }
    }

    fn GetIDsOfNames(
        &self,
        _: *const GUID,
        names: *const PCWSTR,
        count: u32,
        locale: u32,
        ids: *mut i32,
    ) -> Result<()> {
        unsafe { DispGetIDsOfNames(&self.GetTypeInfo(0, locale)?, names, count, ids) }
    }

    fn Invoke(
        &self,
        id: i32,
        _: *const GUID,
        locale: u32,
        flags: DISPATCH_FLAGS,
        args: *const DISPPARAMS,
        result: *mut VARIANT,
        ex: *mut EXCEPINFO,
        arg_error: *mut u32,
    ) -> Result<()> {
        let this: IAccessible = self.to_interface();
        unsafe {
            DispInvoke(
                this.as_raw(),
                &self.GetTypeInfo(0, locale)?,
                id,
                flags.0,
                args.cast_mut(),
                result,
                ex,
                arg_error,
            )
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ui::Page;
    use codex_meter::report::{Day, Totals};
    use std::sync::Arc;
    use windows::Win32::UI::Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass};
    use windows::core::w;

    fn index(tree: &Tree, action: Action) -> usize {
        tree.nodes
            .iter()
            .position(|n| n.target.is_some_and(|(_, a)| a == action))
            .unwrap()
    }

    fn main_tree(m: &Model) -> Rc<Tree> {
        Rc::new(Tree::build(m, Kind::Main, 990., 720., 1.5, false, true))
    }

    #[test]
    fn scaled_mini_and_main_controls_have_names_and_match_hit_testing() {
        let m = Model::default();
        for (k, w, h) in [(Kind::Mini, 300., 138.), (Kind::Main, 990., 720.)] {
            for scale in [0.72, 1., 1.25, 1.5, 2.] {
                let tree = Tree::build(&m, k, w, h, scale, false, false);
                assert!(tree.focus.is_none());
                assert!(tree.nodes.iter().any(|n| n.role == ROLE_SYSTEM_STATICTEXT));
                assert!(tree.nodes.iter().all(|n| !n.name.trim().is_empty()));
                if k == Kind::Mini {
                    assert!(!tree.nodes[0].value.is_empty());
                }
                assert_eq!(tree.hit(POINT { x: -1, y: 0 }), None);
                let i = index(
                    &tree,
                    if k == Kind::Mini {
                        Action::Show
                    } else {
                        Action::Close
                    },
                );
                let node = &tree.nodes[i];
                let r = node.bounds;
                let p = POINT {
                    x: (r.left + r.right) / 2,
                    y: (r.top + r.bottom) / 2,
                };
                assert_eq!(tree.hit(p), Some(i));
                assert_eq!(
                    ui::hit(&m, k, w, h, p.x as f32 / scale, p.y as f32 / scale),
                    ui::Hit::Button(node.enabled_target().unwrap().1)
                );
            }
            let hidden = Tree::build(&m, k, 0., 0., 1., false, false);
            assert_eq!(hidden.nodes.len(), 1);
            assert_eq!(hidden.nodes[0].state, STATE_SYSTEM_OFFSCREEN.0);
        }
    }

    #[test]
    fn simple_children_expose_focus_values_and_selection_and_expire_on_reorder() -> Result<()> {
        let h = HWND::default(); // No Windows messages are posted in this test.
        let mut m = Model::default();
        m.action(Action::Page(Page::Settings));
        Arc::make_mut(&mut m.data).days = vec![Day {
            day: "2025-04-15".into(),
            totals: Totals {
                tokens: 12345,
                ..Default::default()
            },
        }]
        .into();
        let tree = main_tree(&m);
        let i = index(&tree, Action::Day(0));
        m.focus = Some(tree.nodes[i].enabled_target().unwrap().0);
        publish(h, main_tree(&m));
        let (obj, generation) = CURRENT.with_borrow(|slot| {
            let s = slot.as_ref().unwrap();
            (s.provider.clone(), WPARAM(s.generation))
        });
        let day = VARIANT::from(i as i32);
        unsafe {
            assert_eq!(obj.accChildCount()? as usize, tree.nodes.len() - 1);
            assert_eq!(
                i32::try_from(&obj.accNavigate(NAVDIR_FIRSTCHILD as i32, &0.into())?)?,
                1
            );
            assert_eq!(i32::try_from(&obj.accFocus()?)?, i as i32);
            assert_ne!(
                i32::try_from(&obj.get_accState(&day)?)? as u32 & STATE_SYSTEM_FOCUSED,
                0
            );
            assert_eq!(
                i32::try_from(&obj.get_accRole(&day)?)? as u32,
                ROLE_SYSTEM_PUSHBUTTON
            );
            assert!(obj.get_accName(&day)?.to_string().contains("2025-04-15"));
            assert!(obj.get_accValue(&day)?.to_string().contains("12,345"));
            assert!(obj.get_accName(&(-1).into()).is_err());
            assert!(obj.get_accRole(&VARIANT::from("1")).is_err());
            let selected = obj.accSelection()?;
            assert_eq!(
                i32::try_from(&selected)? as usize,
                index(&tree, Action::Page(Page::Settings))
            );
            assert_eq!(
                i32::try_from(&obj.get_accRole(&selected)?)? as u32,
                ROLE_SYSTEM_PAGETAB
            );
            assert!(command(h, generation, LPARAM(i as isize)).is_some());
            Arc::make_mut(&mut m.data).days = Arc::default();
            publish(h, main_tree(&m));
            assert_eq!(
                obj.accChildCount().unwrap_err().code(),
                CO_E_OBJNOTCONNECTED
            );
            assert!(command(h, generation, LPARAM(i as isize)).is_none());
            destroy(h);
        }
        Ok(())
    }

    // A private message-only window has no pixels, activation, or tray icon.
    // Exercise the actual oleacc marshal/unmarshal and posted command path.
    unsafe extern "system" fn test_proc(
        h: HWND,
        msg: u32,
        w: WPARAM,
        l: LPARAM,
        _: usize,
        _: usize,
    ) -> LRESULT {
        if msg == WM_GETOBJECT
            && let Some(result) = get_object(h, w, l, || {
                publish(h, main_tree(&Model::default()));
            })
        {
            return result;
        }
        unsafe { DefSubclassProc(h, msg, w, l) }
    }

    struct TestHost(HWND);
    impl Drop for TestHost {
        fn drop(&mut self) {
            destroy(self.0);
            unsafe {
                if !self.0.is_invalid() {
                    let _ = RemoveWindowSubclass(self.0, Some(test_proc), 1);
                    let _ = DestroyWindow(self.0);
                }
                CoUninitialize();
            }
        }
    }

    #[test]
    fn getobject_and_default_action_roundtrip_on_private_message_queue() -> Result<()> {
        unsafe {
            CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()?;
            let mut host = TestHost(HWND::default());
            host.0 = CreateWindowExW(
                WINDOW_EX_STYLE::default(),
                w!("STATIC"),
                w!(""),
                WINDOW_STYLE::default(),
                0,
                0,
                0,
                0,
                Some(HWND_MESSAGE),
                None,
                None,
                None,
            )?;
            let h = host.0;
            SetWindowSubclass(h, Some(test_proc), 1, 0).ok()?;
            let mut m = Model::default();
            let tree = main_tree(&m);
            let i = index(&tree, Action::Refresh);
            let refresh = VARIANT::from(i as i32);
            assert!(get_object(h, WPARAM(0), LPARAM(0), || panic!("unexpected object")).is_none());
            assert!(!active(h));
            let mut result: Option<IAccessible> = None;
            AccessibleObjectFromWindow(
                h,
                OBJID_CLIENT.0 as u32,
                &IAccessible::IID,
                (&raw mut result).cast(),
            )?;
            assert!(active(h));
            let obj = result.unwrap();
            let mut event_obj = None;
            let mut child = VARIANT::default();
            AccessibleObjectFromEvent(
                h,
                OBJID_CLIENT.0 as u32,
                i as u32,
                &mut event_obj,
                &mut child,
            )?;
            assert_eq!(i32::try_from(&child)?, i as i32);
            assert_eq!(
                event_obj.unwrap().get_accName(&child)?,
                obj.get_accName(&refresh)?
            );
            let mut resolved = HWND::default();
            WindowFromAccessibleObject(&obj, Some(&mut resolved))?;
            assert_eq!(resolved, h);
            let mut children = vec![VARIANT::default(); obj.accChildCount()? as usize];
            let mut obtained = 0;
            AccessibleChildren(&obj, 0, &mut children, &mut obtained)?;
            assert_eq!(obtained as usize, tree.nodes.len() - 1);
            assert_eq!(i32::try_from(&children[i - 1])?, i as i32);
            let (mut x, mut y, mut w, mut hgt) = (0, 0, 0, 0);
            obj.accLocation(&mut x, &mut y, &mut w, &mut hgt, &refresh)?;
            assert!(w > 0 && hgt > 0);
            assert_eq!(
                i32::try_from(&obj.accHitTest(x + w / 2, y + hgt / 2)?)?,
                i as i32
            );
            let mut dispid = 0;
            obj.GetIDsOfNames(&GUID::zeroed(), &w!("accChildCount"), 1, 0, &mut dispid)?;
            let mut count = VARIANT::default();
            obj.Invoke(
                dispid,
                &GUID::zeroed(),
                0,
                DISPATCH_PROPERTYGET,
                &DISPPARAMS::default(),
                Some(&mut count),
                None,
                None,
            )?;
            assert_eq!(i32::try_from(&count)?, obtained);
            assert!(!obj.get_accDefaultAction(&refresh)?.is_empty());
            obj.accSelect(SELFLAG_TAKEFOCUS as i32, &refresh)?;
            obj.accDoDefaultAction(&refresh)?;
            let mut msg = MSG::default();
            for invoke in [false, true] {
                assert!(PeekMessageW(&mut msg, Some(h), COMMAND, COMMAND, PM_REMOVE).as_bool());
                let (_, a, op) = command(h, msg.wParam, msg.lParam).unwrap();
                assert_eq!((a, op), (Action::Refresh, invoke));
            }
            Arc::make_mut(&mut m.data).busy = true;
            publish(h, main_tree(&m));
            assert_ne!(
                i32::try_from(&obj.get_accState(&refresh)?)? as u32 & STATE_SYSTEM_UNAVAILABLE.0,
                0
            );
            assert!(command(h, msg.wParam, msg.lParam).is_none());
            assert!(obj.accDoDefaultAction(&refresh).is_err());
            assert!(!PeekMessageW(&mut msg, Some(h), COMMAND, COMMAND, PM_REMOVE).as_bool());
            destroy(h);
            assert!(obj.accChildCount().is_err());
        }
        Ok(())
    }
}
