//! Monochrome icons in a 24 × 24 view box. Coordinates denote stroke centres.
use crate::canvas::{Canvas, rect};

#[derive(Clone, Copy)]
#[allow(dead_code)] // Shared glyph set also used for alternative layouts.
pub enum Icon {
    Panel,
    Back,
    Forward,
    Home,
    Calendar,
    Chart,
    Wallet,
    History,
    Mini,
    Settings,
    Database,
    Sync,
    Moon,
    Sun,
    Monitor,
    Clock,
    ArrowRight,
    ArrowUpRight,
    Left,
    Right,
    Down,
    Close,
    Minimize,
    Maximize,
    Restore,
    Info,
    Check,
    Alert,
    Trend,
    Layers,
    Exit,
    Expand,
    Pin,
    Activity,
    Folder,
}

type Point = (f32, f32);

pub fn draw(c: &Canvas, icon: Icon, x: f32, y: f32, size: f32, color: u32) {
    let s = size / 24.;
    let width = 1.7 * s;
    let line = |(u, v): Point, (p, q): Point| {
        c.line(x + u * s, y + v * s, x + p * s, y + q * s, width, color);
    };
    let path = |points: &[Point]| {
        for segment in points.windows(2) {
            line(segment[0], segment[1]);
        }
    };
    let ring = |u, v, r| c.ring(x + u * s, y + v * s, r * s, width, color);
    let dot = |u: f32, v: f32, r: f32| {
        c.fill(
            rect(x + (u - r) * s, y + (v - r) * s, 2. * r * s, 2. * r * s),
            r * s,
            color,
        );
    };

    // Clockwise from the right. Keep short arcs sparse to avoid repeatedly
    // painting overlapping round caps at small display sizes.
    let arc = |(cx, cy): Point, (rx, ry): Point, start: f32, end: f32| {
        let angle = (end - start).to_radians();
        let steps = (angle.abs() * rx.max(ry).sqrt()).ceil() as usize;
        let at = |a: f32| (cx + rx * a.cos(), cy + ry * a.sin());
        let mut prev = at(start.to_radians());
        for i in 1..=steps {
            let next = at(start.to_radians() + angle * i as f32 / steps as f32);
            line(prev, next);
            prev = next;
        }
    };
    let frame = |left: f32, top: f32, right: f32, bottom: f32, r: f32| {
        let (l, t, h, b) = (left + r, top + r, right - r, bottom - r);
        line((l, top), (h, top));
        arc((h, t), (r, r), 270., 360.);
        line((right, t), (right, b));
        arc((h, b), (r, r), 0., 90.);
        line((h, bottom), (l, bottom));
        arc((l, b), (r, r), 90., 180.);
        line((left, b), (left, t));
        arc((l, t), (r, r), 180., 270.);
    };
    let hands = || path(&[(12., 7.), (12., 12.), (15.5, 14.2)]);
    match icon {
        Icon::Panel => {
            frame(2.5, 4., 21.5, 20., 3.);
            line((9., 4.), (9., 20.));
        }
        Icon::Back => {
            path(&[(11., 5.), (4., 12.), (11., 19.)]);
            line((4., 12.), (20., 12.));
        }
        Icon::Forward | Icon::ArrowRight => {
            path(&[(13., 5.), (20., 12.), (13., 19.)]);
            line((4., 12.), (20., 12.));
        }
        Icon::Home => {
            path(&[
                (3.3, 10.),
                (3.8, 8.8),
                (11., 3.2),
                (12., 2.9),
                (13., 3.2),
                (20.2, 8.8),
                (20.7, 10.),
                (20.7, 18.5),
            ]);
            arc((18.2, 18.5), (2.5, 2.5), 0., 90.);
            path(&[(18.2, 21.), (14.8, 21.), (14.8, 15.)]);
            arc((12., 15.), (2.8, 2.8), 180., 360.);
            path(&[(9.2, 15.), (9.2, 21.), (5.8, 21.)]);
            arc((5.8, 18.5), (2.5, 2.5), 90., 180.);
            line((3.3, 18.5), (3.3, 10.));
        }
        Icon::Calendar => {
            frame(3., 4.5, 21., 21., 2.8);
            for u in [7.5, 16.5] {
                line((u, 2.5), (u, 6.5));
            }
            line((3., 10.), (21., 10.));
            for u in [7.5, 12., 16.5] {
                dot(u, 14., 1.);
            }
            dot(7.5, 17.5, 1.);
            dot(12., 17.5, 1.);
        }
        Icon::Chart => {
            for (u, top) in [(4., 14.), (9.3, 8.), (14.7, 11.), (20., 3.5)] {
                line((u, top), (u, 20.));
            }
        }
        Icon::Wallet => {
            line((3., 6.5), (3., 17.5));
            arc((5.5, 17.5), (2.5, 2.5), 90., 180.);
            line((5.5, 20.), (18.5, 20.));
            arc((18.5, 17.5), (2.5, 2.5), 0., 90.);
            line((21., 17.5), (21., 10.5));
            arc((18.5, 10.5), (2.5, 2.5), 270., 360.);
            line((18.5, 8.), (5.5, 8.));
            arc((5.5, 6.), (2.5, 2.), 90., 270.);
            line((5.5, 4.), (17.5, 4.));
            dot(16.5, 14., 1.3);
        }
        Icon::History => {
            arc((12., 12.), (9., 9.), -158., 150.);
            path(&[(3., 3.5), (3., 9.), (8.5, 9.)]);
            hands();
        }
        Icon::Mini => {
            frame(2.5, 4., 21.5, 20., 3.);
            frame(11.5, 11., 18., 16.5, 1.);
        }
        Icon::Settings => {
            // Six lobes with rounded shoulders and a clear centre.
            let radial = |degrees: f32, r: f32| {
                let (sin, cos) = degrees.to_radians().sin_cos();
                (12. + cos * r, 12. + sin * r)
            };
            for axis in [30., 90., 150., 210., 270., 330.] {
                path(&[
                    radial(axis - 30., 7.7),
                    radial(axis - 17., 7.9),
                    radial(axis - 10., 9.9),
                    radial(axis + 10., 9.9),
                    radial(axis + 17., 7.9),
                    radial(axis + 30., 7.7),
                ]);
            }
            ring(12., 12., 3.3);
        }
        Icon::Database => {
            arc((12., 6.), (8., 3.), 0., 360.);
            for u in [4., 20.] {
                line((u, 6.), (u, 18.));
            }
            for v in [12., 18.] {
                arc((12., v), (8., 3.), 0., 180.);
            }
        }
        Icon::Sync => {
            arc((12., 12.), (9., 9.), 201., 340.);
            path(&[(21., 3.5), (21., 9.), (15.5, 9.)]);
            arc((12., 12.), (9., 9.), 21., 160.);
            path(&[(3., 20.5), (3., 15.), (8.5, 15.)]);
        }
        Icon::Moon => {
            arc((12., 12.), (9.2, 9.2), 21.83, 248.17);
            arc((16., 8.), (8.7, 8.7), 58.54, 211.46);
        }
        Icon::Sun => {
            ring(12., 12., 4.8);
            for i in 0..8 {
                let (dy, dx) = (i as f32 * std::f32::consts::FRAC_PI_4).sin_cos();
                line(
                    (12. + 8. * dx, 12. + 8. * dy),
                    (12. + 10. * dx, 12. + 10. * dy),
                );
            }
        }
        Icon::Monitor => {
            frame(2.5, 3.5, 21.5, 16.5, 2.5);
            line((12., 16.5), (12., 20.5));
            line((8., 20.5), (16., 20.5));
        }
        Icon::Clock => {
            ring(12., 12., 9.);
            hands();
        }
        Icon::ArrowUpRight => {
            line((5.5, 18.5), (18.5, 5.5));
            path(&[(7., 5.5), (18.5, 5.5), (18.5, 17.)]);
        }
        Icon::Left => path(&[(15., 5.5), (8.5, 12.), (15., 18.5)]),
        Icon::Right => path(&[(9., 5.5), (15.5, 12.), (9., 18.5)]),
        Icon::Down => path(&[(5.5, 9.), (12., 15.5), (18.5, 9.)]),
        Icon::Close => {
            line((5., 5.), (19., 19.));
            line((5., 19.), (19., 5.));
        }
        Icon::Minimize => line((4.5, 12.), (19.5, 12.)),
        Icon::Maximize => frame(5., 5., 19., 19., 1.8),
        Icon::Restore => {
            frame(4., 8., 16., 20., 1.6);
            path(&[
                (8., 8.),
                (8., 5.5),
                (8.5, 4.5),
                (9.5, 4.),
                (18.5, 4.),
                (19.5, 4.5),
                (20., 5.5),
                (20., 14.5),
                (19.5, 15.5),
                (18.5, 16.),
                (16., 16.),
            ]);
        }
        Icon::Info => {
            ring(12., 12., 9.);
            dot(12., 8., 1.1);
            line((12., 11.5), (12., 16.5));
        }
        Icon::Check => path(&[(4., 12.5), (9.5, 18.), (20., 6.5)]),
        Icon::Alert => {
            path(&[
                (10.4, 4.),
                (11., 3.3),
                (12., 3.),
                (13., 3.3),
                (13.6, 4.),
                (21.2, 17.6),
                (21.4, 18.7),
                (21., 19.7),
                (20., 20.3),
                (4., 20.3),
                (3., 19.7),
                (2.6, 18.7),
                (2.8, 17.6),
                (10.4, 4.),
            ]);
            line((12., 9.), (12., 13.));
            dot(12., 16.5, 1.);
        }
        Icon::Trend => {
            path(&[(2.5, 18.), (9., 11.5), (13., 15.5), (21.5, 6.)]);
            path(&[(15., 6.), (21.5, 6.), (21.5, 12.5)]);
        }
        Icon::Layers => {
            path(&[(2.5, 7.5), (12., 3.), (21.5, 7.5), (12., 12.), (2.5, 7.5)]);
            for v in [12., 16.5] {
                path(&[(2.5, v), (12., v + 4.5), (21.5, v)]);
            }
        }
        Icon::Exit => {
            line((12., 3.5), (5.5, 3.5));
            arc((5.5, 6.), (2.5, 2.5), 180., 270.);
            line((3., 6.), (3., 18.));
            arc((5.5, 18.), (2.5, 2.5), 90., 180.);
            line((5.5, 20.5), (12., 20.5));
            line((9., 12.), (21., 12.));
            path(&[(16., 7.), (21., 12.), (16., 17.)]);
        }
        Icon::Expand => {
            for u in [4., 20.] {
                for v in [4., 20.] {
                    path(&[((u + 12.) * 0.5, v), (u, v), (u, (v + 12.) * 0.5)]);
                }
            }
        }
        Icon::Pin => {
            line((12.5, 2.5), (21.5, 11.5));
            path(&[
                (14., 4.),
                (9., 9.),
                (5., 9.),
                (4., 10.),
                (14., 20.),
                (15., 19.),
                (15., 15.),
                (20., 10.),
            ]);
            line((9., 15.), (3., 21.));
        }
        Icon::Activity => path(&[
            (2., 12.),
            (6.5, 12.),
            (9.5, 3.),
            (14.5, 21.),
            (17.5, 12.),
            (22., 12.),
        ]),
        Icon::Folder => {
            path(&[
                (2.5, 6.5),
                (3., 5.),
                (4.5, 4.),
                (9., 4.),
                (12., 7.),
                (19., 7.),
            ]);
            arc((19., 9.5), (2.5, 2.5), 270., 360.);
            line((21.5, 9.5), (21.5, 17.5));
            arc((19., 17.5), (2.5, 2.5), 0., 90.);
            line((19., 20.), (5., 20.));
            arc((5., 17.5), (2.5, 2.5), 90., 180.);
            line((2.5, 17.5), (2.5, 6.5));
        }
    }
}
