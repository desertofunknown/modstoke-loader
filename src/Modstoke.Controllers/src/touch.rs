//! Touchpad gestures on a DualSense: a quick stroke of one finger up, down, left or right, or a tap of two fingers.
//! Read from the pad's two touch points at its report rate, so a flick between two game frames still counts. A stroke
//! is judged when the last finger lifts; one that clicked the pad, rested, or wandered is no gesture.

/// One of the touchpad's two touch points, in the pad's own units (0 to 1919 across, 0 to 1079 down).
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Point {
    pub down: bool,
    /// Counts up with each new touch.
    pub id: u8,
    pub x: u16,
    pub y: u16,
}

/// What a stroke was. The numbers are the bits `mc_gestures` sets, one above another.
pub mod gesture {
    pub const SWIPE_UP: u32 = 1;
    pub const SWIPE_DOWN: u32 = 2;
    pub const SWIPE_LEFT: u32 = 3;
    pub const SWIPE_RIGHT: u32 = 4;
    pub const TWO_FINGER_TAP: u32 = 5;
}

// The surface is about 2.2 times wider than tall but counts 1920 by 1080, so a step down it is about 1.25 times as far
// as a step across.
const DOWN_TO_ACROSS: f32 = 1.25;
// A swipe goes at least this far (units across, about 13 mm) in at most this long, and mostly one way. Tuned on Alex's
// pad: his swipes took 120 to 410 ms, and a thumb swiping up arcs toward its own side (869 across for 1349 up).
const SWIPE_DISTANCE: f32 = 450.0;
const SWIPE_MS: u64 = 550;
const SWIPE_STRAIGHTNESS: f32 = 1.3;
// A tap: both fingers down within this of each other, all over in this long, neither moving further than this.
// Fingers rolling on and off the surface read as 200 to 300 units of travel in a real tap.
const TAP_TOGETHER_MS: u64 = 150;
const TAP_MS: u64 = 350;
const TAP_TRAVEL: f32 = 360.0;

#[derive(Clone, Copy, Debug)]
struct Finger {
    id: u8,
    from: (f32, f32),
    to: (f32, f32),
    at: u64,
}

impl Finger {
    fn new(point: &Point, at: u64) -> Finger {
        let place = (point.x as f32, point.y as f32 * DOWN_TO_ACROSS);
        Finger { id: point.id, from: place, to: place, at }
    }

    fn travel(&self) -> (f32, f32) {
        (self.to.0 - self.from.0, self.to.1 - self.from.1)
    }
}

#[derive(Debug)]
struct Stroke {
    start: u64,
    first: Finger,
    second: Option<Finger>,
    clicked: bool,
}

/// Follows strokes on one pad.
#[derive(Debug, Default)]
pub struct Gestures {
    stroke: Option<Stroke>,
}

impl Gestures {
    /// Takes one report's touch points, whether the pad is clicked down, and the time in ms; returns a gesture when a
    /// stroke ends as one.
    pub fn feed(&mut self, points: &[Point; 2], clicked: bool, now: u64) -> Option<u32> {
        let mut down = points.iter().filter(|point| point.down);
        let Some(stroke) = &mut self.stroke else {
            let first = down.next()?;
            self.stroke = Some(Stroke {
                start: now,
                first: Finger::new(first, now),
                second: down.next().map(|second| Finger::new(second, now)),
                clicked,
            });
            return None;
        };
        let mut any = false;
        for point in down {
            any = true;
            let place = (point.x as f32, point.y as f32 * DOWN_TO_ACROSS);
            if point.id == stroke.first.id {
                stroke.first.to = place;
            } else {
                match &mut stroke.second {
                    Some(second) if second.id == point.id => second.to = place,
                    Some(_) => {}
                    None => stroke.second = Some(Finger::new(point, now)),
                }
            }
        }
        stroke.clicked |= clicked;
        if any {
            return None;
        }
        self.stroke.take().and_then(|stroke| stroke.judge(now))
    }
}

impl Stroke {
    fn judge(&self, now: u64) -> Option<u32> {
        let took = now.saturating_sub(self.start);
        if self.clicked {
            return None;
        }
        match self.second {
            None if took <= SWIPE_MS => {
                let (across, down) = self.first.travel();
                let (wide, tall) = (across.abs(), down.abs());
                if wide >= SWIPE_DISTANCE && wide >= tall * SWIPE_STRAIGHTNESS {
                    Some(if across > 0.0 { gesture::SWIPE_RIGHT } else { gesture::SWIPE_LEFT })
                } else if tall >= SWIPE_DISTANCE && tall >= wide * SWIPE_STRAIGHTNESS {
                    Some(if down > 0.0 { gesture::SWIPE_DOWN } else { gesture::SWIPE_UP })
                } else {
                    None
                }
            }
            Some(second) if took <= TAP_MS && second.at.saturating_sub(self.first.at) <= TAP_TOGETHER_MS => {
                let still = |finger: &Finger| {
                    let (across, down) = finger.travel();
                    across.hypot(down) <= TAP_TRAVEL
                };
                (still(&self.first) && still(&second)).then_some(gesture::TWO_FINGER_TAP)
            }
            _ => None,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NONE: Point = Point { down: false, id: 0, x: 0, y: 0 };

    fn at(id: u8, x: u16, y: u16) -> Point {
        Point { down: true, id, x, y }
    }

    // Plays a stroke of one finger from one place to another over `ms`, one report each 4 ms, then lifts it.
    fn stroke(gestures: &mut Gestures, from: (u16, u16), to: (u16, u16), ms: u64, clicked: bool) -> Option<u32> {
        let steps = ms / 4;
        for step in 0..=steps {
            let f = step as f32 / steps.max(1) as f32;
            let x = from.0 as f32 + (to.0 as f32 - from.0 as f32) * f;
            let y = from.1 as f32 + (to.1 as f32 - from.1 as f32) * f;
            assert_eq!(gestures.feed(&[at(7, x as u16, y as u16), NONE], clicked, 1000 + step * 4), None);
        }
        gestures.feed(&[NONE, NONE], false, 1000 + steps * 4 + 4)
    }

    #[test]
    fn quick_strokes_are_swipes_their_way() {
        let mut gestures = Gestures::default();
        assert_eq!(stroke(&mut gestures, (960, 900), (960, 300), 160, false), Some(gesture::SWIPE_UP));
        assert_eq!(stroke(&mut gestures, (960, 200), (960, 800), 160, false), Some(gesture::SWIPE_DOWN));
        assert_eq!(stroke(&mut gestures, (1500, 540), (700, 560), 200, false), Some(gesture::SWIPE_LEFT));
        assert_eq!(stroke(&mut gestures, (400, 540), (1300, 500), 200, false), Some(gesture::SWIPE_RIGHT));
        // A thumb swiping up arcs to its own side, as one of Alex's did.
        assert_eq!(stroke(&mut gestures, (500, 1060), (1369, 0), 320, false), Some(gesture::SWIPE_UP));
    }

    #[test]
    fn slow_short_crooked_or_clicked_strokes_are_nothing() {
        let mut gestures = Gestures::default();
        assert_eq!(stroke(&mut gestures, (960, 900), (960, 300), 900, false), None, "too slow: a thumb resting and moving");
        assert_eq!(stroke(&mut gestures, (960, 600), (960, 450), 100, false), None, "too short");
        assert_eq!(stroke(&mut gestures, (300, 900), (900, 300), 200, false), None, "diagonal");
        assert_eq!(stroke(&mut gestures, (960, 900), (960, 300), 160, true), None, "the pad was clicked");
    }

    #[test]
    fn two_fingers_down_and_up_together_are_a_tap() {
        let mut gestures = Gestures::default();
        assert_eq!(gestures.feed(&[at(3, 600, 500), at(4, 1300, 520)], false, 0), None);
        assert_eq!(gestures.feed(&[at(3, 610, 505), at(4, 1305, 515)], false, 80), None);
        assert_eq!(gestures.feed(&[NONE, at(4, 1305, 515)], false, 120), None);
        assert_eq!(gestures.feed(&[NONE, NONE], false, 150), Some(gesture::TWO_FINGER_TAP));
        // Fingers rolling off the surface as they lift, as in Alex's taps.
        assert_eq!(gestures.feed(&[at(9, 700, 600), at(10, 1200, 600)], false, 500), None);
        assert_eq!(gestures.feed(&[at(9, 875, 398), at(10, 1130, 764)], false, 660), None);
        assert_eq!(gestures.feed(&[NONE, NONE], false, 664), Some(gesture::TWO_FINGER_TAP));
        // The second finger coming much later, or held long, is no tap.
        assert_eq!(gestures.feed(&[at(5, 600, 500), NONE], false, 1000), None);
        assert_eq!(gestures.feed(&[at(5, 600, 500), at(6, 1300, 520)], false, 1200), None);
        assert_eq!(gestures.feed(&[NONE, NONE], false, 1250), None);
        assert_eq!(gestures.feed(&[at(7, 600, 500), at(8, 1300, 520)], false, 2000), None);
        assert_eq!(gestures.feed(&[NONE, NONE], false, 2600), None);
    }

    #[test]
    fn a_second_finger_spoils_a_swipe() {
        let mut gestures = Gestures::default();
        assert_eq!(gestures.feed(&[at(1, 960, 900), NONE], false, 0), None);
        assert_eq!(gestures.feed(&[at(1, 960, 600), at(2, 400, 500)], false, 60), None);
        assert_eq!(gestures.feed(&[at(1, 960, 300), at(2, 400, 500)], false, 120), None);
        assert_eq!(gestures.feed(&[NONE, NONE], false, 160), None);
    }
}
