"""H: the render bot's commands for fully undressing, H scenes, positions, motions, thrusting, ejaculation and every body
fluid fired (kksbot.h.HBot). Documented apart, in docs/bot_h; ordinary scripts use kksbot.Bot and never this.

A script that imports this opens the h module (its hello says so, in the audit); body fluids also need caps=['fluids'].
"""
from .core import Bot, job_text  # noqa: F401  (job_text used by hscene / job)


class HBot(Bot):
    """A script's handle for H work. As kksbot.Bot, plus the H keys in jobs and the fluid settings.

    caps: 'config' (bridge settings), 'fluids' (body fluids fired: the test jet, the H liquids' tests, ejaculation).

        from kksbot.h import HBot
        with HBot(caps=['config', 'fluids']) as h:
            h.job('lying', mode='freeh', heroine=card, outfit=1, pose='aibu/1/kha_f_01', nude=True, shots='bodyonly',
                  bodyviews='cf_j_spine01@0.4@-45@40')
    """

    MODULES = ('core', 'h')

    def _check(self, text):
        pass  # H keys allowed here; the bot checks the declared capabilities

    def job(self, name, **keys):
        """Runs one job, H keys allowed (mode=freeh, pose, hmotion, nude, siru, malesilhouette; docs/bot_h/H与射精.md)."""
        return self.job_text(job_text(name, **keys))

    def hscene(self, name, **keys):
        """Loads a Free H scene and keeps it for shots(), pose(), motion(), nude(), finish(): heroine, outfit, map /
        mapmatch, timezone, pose, hmotion, malesilhouette, nude, siru, mouth, sweat, lights, settle (docs/bot_h).
        direct=0: through the title's Free H menu as before 2026-11-18 (the default enters Free H directly: the same H scene,
        no menu scene, no fixed waits - WP9 9B)."""
        keys.setdefault('mode', 'freeh')
        from .core import _kept_note
        return _kept_note(self.call('hscene', text=job_text(name, **keys)))

    def reset(self):
        """The kept H scene back to its load in place, no reload (2026-11-18, WP9 9D): the liquid reset (every particle, the
        wetness on every surface, the liquid line's LiquidApi.ResetAll), the game's body fluid layers, the position, the held
        motion and the clothes as at the load; the next hscene with the same keys reuses it. Settings the script holds stay.
        Then shots as after a load (they wait by conditions). Returns what was put back."""
        return self.call('reset')

    def pose(self, pose):
        """The kept H scene's position: '<mode>/<id>[/<female controller>]', e.g. 'aibu/1/kha_f_01' (lying on her back),
        'sonyu/1'. The scene may move her: frame after it. Returns the animation, its state, her hips' position."""
        return self.call('pose', pose=pose)

    def motion(self, motion=''):
        """The kept H scene's motion held: '<state>[@<speed 0-1>]', e.g. 'WLoop@0.5'; '' stops holding it."""
        return self.call('motion', motion=motion)

    def nude(self, on=True):
        """The kept H scene's heroine fully undressed (on=False: dressed again)."""
        return self.call('nude', on=on)

    CLOTHES = {'top': 0, 'bottom': 1, 'bra': 2, 'shorts': 3, 'gloves': 4, 'pantyhose': 5, 'socks': 6, 'shoes': 7}
    ON, HALF, OFF = 0, 1, 2

    def clothes(self, states=None, who=0, **by_name):
        """Pieces of clothes put in a state as the game's clothes buttons do: on (0), half (1: a top lifted, a bottom or
        shorts pulled aside, where the piece has a half state) or off (2). states: {kind: state} with kind 0 top, 1 bottom,
        2 bra, 3 shorts, 4 gloves, 5 pantyhose, 6 socks, 7 shoes - or by name: clothes(top=1, bra=1, bottom=1, shorts=1).
        Nothing given: only the report. Returns {'states': {name: state}, 'worn': [names], 'half': [names with a half
        state], 'refused': [why a piece was left alone]}."""
        pairs = dict(states or {})
        for name, state in by_name.items():
            if name not in self.CLOTHES:
                raise ValueError('no clothes kind %r (%s)' % (name, ', '.join(self.CLOTHES)))
            pairs[self.CLOTHES[name]] = state
        text = ','.join('%d:%d' % (self.CLOTHES.get(k, k) if isinstance(k, str) else k, v) for k, v in pairs.items())
        return self.call('clothes', states=text, who=who)

    def finish(self, inside=False):
        """The game's own finish (M_OUT_Start, or M_IN_Start inside): the game's emitter fires as the animation passes 0.8.
        Needs caps=['fluids'] and the male drawn (malesilhouette), not hidden."""
        return self.call('finish', inside=inside)

    def set_fluid(self, section, key, value):
        """A body-fluid setting (the test jet, H liquids' tests, ejaculation) until the script ends; needs caps=['config',
        'fluids']."""
        return self.call('fluid_set', section=section, key=key, value=str(value))
