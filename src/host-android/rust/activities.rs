//! Which of the app's screens the run listens to, and when it runs frames. Android calls a screen an activity, and makes a new one while an old one is still going whenever it likes: a second launch, a setting that recreates them. The run is the process's, not an activity's, so it goes on in the newest, and what an older one still has to say changes nothing. Nothing here is Android's, so it is tested where the engine builds.

/// The activities by the numbers the host's C# gives them.
#[derive(Default)]
pub struct Activities {
    current: Option<u64>,
    shown: bool,
    ending: bool,
}

impl Activities {
    /// A new activity takes the run over, one that was about to end included: a player who closed the last one and launched the app again before the engine heard of either wants it open. Returns whether the one before was on the screen, whose window the run is still in.
    pub fn attach(&mut self, activity: u64) -> bool {
        self.current = Some(activity);
        self.ending = false;
        std::mem::take(&mut self.shown)
    }

    /// The run's activity is gone. One closed for good ends the run; one Android may make again leaves it waiting. Nothing for an older one, whose successor is here.
    pub fn detach(&mut self, activity: u64, for_good: bool) {
        if !self.is_current(activity) {
            return;
        }
        self.current = None;
        self.shown = false;
        self.ending |= for_good;
    }

    pub fn is_current(&self, activity: u64) -> bool {
        self.current == Some(activity)
    }

    /// The activity came onto the screen or left it. Returns whether that is news of the run's.
    pub fn show(&mut self, activity: u64, shown: bool) -> bool {
        if !self.is_current(activity) || self.shown == shown {
            return false;
        }
        self.shown = shown;
        true
    }

    pub fn current(&self) -> Option<u64> {
        self.current
    }

    pub fn shown(&self) -> bool {
        self.shown
    }

    /// Whether the player closed the last screen, which ends the run.
    pub fn ending(&self) -> bool {
        self.ending
    }

    /// Whether to run a frame: the app is on the screen, and the first, which starts the engine, waits until `startable`. A run that is ending needs one more, on the screen or not, for the engine to shut down in.
    pub fn frame_due(&self, started: bool, startable: bool) -> bool {
        if started {
            self.shown || self.ending
        } else {
            self.shown && startable
        }
    }
}

/// How far the process's one run got, which both threads ask.
pub struct Run {
    // The activity it went on in last.
    last: Option<u64>,
    // How often the player launched the app again into an activity it has, and the newest of those the run went on after.
    launches: u64,
    answered: u64,
    end: Option<End>,
}

#[derive(PartialEq)]
enum End {
    // Its engine shut down or failed.
    Over,
    // It never began and won't: the app was launched wrong.
    Refused,
}

impl Run {
    pub const fn new() -> Run {
        Run {
            last: None,
            launches: 0,
            answered: 0,
            end: None,
        }
    }

    /// The run goes on in the activity.
    pub fn went_on_in(&mut self, activity: u64) {
        self.last = Some(activity);
    }

    /// The player launched the app again, which Android tells the activity there is rather than make another. Returns the launch's number, for `answered`.
    pub fn launched(&mut self) -> u64 {
        self.launches += 1;
        self.launches
    }

    /// The run went on after the launch, so the player has the game they asked for.
    pub fn answered(&mut self, launch: u64) {
        self.answered = launch;
    }

    pub fn over(&mut self) {
        self.end = Some(End::Over);
    }

    pub fn refused(&mut self) {
        self.end = Some(End::Refused);
    }

    /// Whether nothing takes what an activity reports any more, so nobody may wait for it.
    pub fn ended(&self) -> bool {
        self.end.is_some()
    }

    /// Whether the run was over before it could go on in the activity, or go on after the app was launched again there, either of which then needs a run of its own. None would do better where the first was refused.
    pub fn missed(&self, activity: u64) -> bool {
        self.end == Some(End::Over)
            && (self.last != Some(activity) || self.answered < self.launches)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
    fn only_an_activity_the_run_ended_ahead_of_missed_it() {
        let mut run = Run::new();
        run.went_on_in(1);
        assert!(!run.ended() && !run.missed(1) && !run.missed(2));
        run.over();
        assert!(run.ended() && !run.missed(1) && run.missed(2));
    }

    #[buckminster_test_support::test]
    fn a_launch_the_run_never_went_on_after_missed_it() {
        let mut run = Run::new();
        run.went_on_in(1);
        let first = run.launched();
        let second = run.launched();
        run.answered(first);
        run.over();
        assert!(run.missed(1));
        run.answered(second);
        assert!(!run.missed(1));
        // Heard of only once it was over.
        run.launched();
        assert!(run.missed(1));
    }

    // Else its activity would be made again, with the same arguments, for ever.
    #[buckminster_test_support::test]
    fn a_refused_run_is_missed_by_none() {
        let mut run = Run::new();
        run.refused();
        run.launched();
        assert!(run.ended() && !run.missed(1));
    }

    #[buckminster_test_support::test]
    fn a_newer_activity_takes_the_run_and_the_older_ones_end_changes_nothing() {
        let mut activities = Activities::default();
        assert!(!activities.attach(1));
        assert!(activities.show(1, true));
        assert!(activities.attach(2));
        assert!(activities.show(2, true));
        assert!(!activities.show(1, false));
        activities.detach(1, true);
        assert!(!activities.ending());
        assert!(activities.shown());
        assert_eq!(activities.current(), Some(2));
    }

    #[buckminster_test_support::test]
    fn only_closing_the_last_activity_for_good_ends_the_run() {
        let mut activities = Activities::default();
        activities.attach(1);
        activities.show(1, true);
        activities.show(1, false);
        activities.detach(1, false);
        assert!(!activities.ending());
        assert!(!activities.frame_due(true, true));
        activities.attach(2);
        activities.show(2, true);
        assert!(activities.frame_due(true, true));
        activities.detach(2, true);
        assert!(activities.ending());
        // To shut down in, though nothing is shown.
        assert!(activities.frame_due(true, true));
        // An engine that never started has nothing to shut down.
        assert!(!activities.frame_due(false, true));
    }

    #[buckminster_test_support::test]
    fn an_activity_attached_before_the_run_ended_takes_it_on() {
        let mut activities = Activities::default();
        activities.attach(1);
        activities.show(1, true);
        activities.show(1, false);
        activities.detach(1, true);
        assert!(!activities.attach(2));
        assert!(!activities.ending());
        assert!(!activities.frame_due(true, true));
        activities.show(2, true);
        assert!(activities.frame_due(true, true));
    }

    #[buckminster_test_support::test]
    fn the_first_frame_waits_for_what_the_engine_needs() {
        let mut activities = Activities::default();
        assert!(!activities.frame_due(false, true));
        activities.attach(1);
        activities.show(1, true);
        assert!(!activities.show(1, true));
        assert!(!activities.frame_due(false, false));
        assert!(activities.frame_due(false, true));
    }
}
