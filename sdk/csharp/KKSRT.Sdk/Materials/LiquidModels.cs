// KKS RT Bridge SDK, the liquid line: what rule packs say about liquids (profiles.liquids) and about how surfaces take them
// (profiles.wetting), rules/1.2. The bridge's GPU liquid (docs/liquid) reads both: a liquid type's density, viscosity
// (with an optional shear-thinning model), surface tension and optics; a surface's contact angles (advancing / receding:
// how it beads and how long a drop stays put), how much it soaks up and how fast (Lucas-Washburn), how it dries and how it
// looks wet. Field names are our own camelCase under kksrt (glTF has no extension for liquids); units are in the Docs.
// basis says whether the profile's main values were measured or estimated; the sources go in doc.

using System.Collections.Generic;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials
{
    public enum ValueBasis
    {
        [DataName("measured")] Measured,   // the main values are published measurements (the source in doc)
        [DataName("estimated")] Estimated, // estimated from similar materials
    }

    public enum LiquidFilm
    {
        [DataName("clear")] Clear,   // the wetness atlas' clear film channel (water, oil)
        [DataName("turbid")] Turbid, // the turbid film channel (milky, opaque liquids)
    }

    public enum ShearModel
    {
        [DataName("cross")] Cross, // mu = mu_inf + (mu0 - mu_inf) / (1 + (K g)^n)
    }

    [Model(Doc = "How a liquid thins under shear (a cream, a gel): the model and its constants.")]
    public sealed class ShearThinningModel : DataModel
    {
        [Field("model", Doc = "cross (Cross 1965). Carreau and yield-stress models may come later.")] public ShearModel? Model;
        [Field("viscosityInfinite", Min = 0, Doc = "Viscosity at very high shear, Pa s.")] public double? ViscosityInfinite;
        [Field("time", Min = 0, Doc = "The time constant K, s: it starts to thin at shear rates around 1/K.")] public double? Time;
        [Field("exponent", Min = 0, Max = 4, Doc = "The exponent n: how sharply it thins (0.5 - 1 typical).")] public double? Exponent;
    }

    [Model(Doc = "A gel's elastic network (design section 62): an upper-convected Maxwell stress beside the viscous one, " +
                 "with a breaking stress past which the network yields and flows. Small-amplitude oscillation then gives " +
                 "G' = G (w lambda)^2 / (1 + (w lambda)^2) and G'' = G w lambda / (1 + (w lambda)^2) + eta w.")]
    public sealed class ElasticityModel : DataModel
    {
        [Field("shearModulus", Min = 0, Doc = "The network's shear modulus G, Pa (the plateau of G'). 0 or absent: no elasticity.")]
        public double? ShearModulus;
        [Field("relaxationTime", Min = 0, Doc = "Its Maxwell relaxation time lambda, s: how long the stored stress takes to fade. " +
                                               "0 or absent: it does not fade (only breaking undoes it).")]
        public double? RelaxationTime;
        [Field("breakingStress", Min = 0, Doc = "The stress at which the network breaks, Pa (von Mises, as a shear stress): past it " +
                                               "the extra deformation is not stored (it flows). 0 or absent: it never breaks.")]
        public double? BreakingStress;
        [Field("coagulationTime", Min = 0, Doc = "How long the network takes to form after the liquid leaves its source, s: it grows as " +
                                                 "1 - exp(-age / t) (a liquid when shot, a gel seconds later). 0 or absent: there at once.")]
        public double? CoagulationTime;
    }

    [Model(Doc = "A liquid type for the bridge's liquid simulation (profiles.liquids).")]
    public sealed class LiquidModel : DataModel
    {
        [Field("label", Doc = "Name shown in the inspector.")] public string Label;
        [Field("basis", Doc = "measured or estimated: where its main values (density, viscosity, surface tension) come from; the source in doc.")]
        public ValueBasis? Basis;
        [Field("density", Min = 1, Doc = "Density, kg/m3 (water at 20 C: 998.2).")] public double? Density;
        [Field("viscosity", Min = 0, Doc = "Dynamic viscosity, Pa s: a Newtonian liquid's, or a shear-thinning one's at rest (water at 20 C: 0.001002).")]
        public double? Viscosity;
        [Field("shearThinning", Doc = "Only for liquids that thin under shear: { model: cross, viscosityInfinite, time, exponent }.")]
        public ShearThinningModel ShearThinning;
        [Field("surfaceTension", Min = 0, Doc = "Surface tension against air, N/m (water at 20 C: 0.0728).")] public double? SurfaceTension;
        [Field("ior", Min = 1, Doc = "Index of refraction (water 1.333). Also what a surface soaked with it darkens by.")] public double? Ior;
        [Field("absorption", Doc = "Absorption coefficient sigma_a per channel, per millimetre (linear RGB).")] public List<double> Absorption;
        [Field("scattering", Doc = "Reduced scattering coefficient sigma_s' per channel, per millimetre (0 for a clear liquid).")] public List<double> Scattering;
        [Field("anisotropy", Doc = "Scattering anisotropy g (the mean cosine of the scattering angle), one value or per channel: the " +
                                   "scattering coefficient is sigma_s = sigma_s' / (1 - g). Near 1 (cells, small fibres) most light scatters " +
                                   "forward by small angles, blurring what is seen through a drop rather than whitening it. Absent: 0.")]
        public List<double> Anisotropy;
        [Field("film", Doc = "clear or turbid: the wetness atlas' film channel it goes into.")] public LiquidFilm? Film;
        [Field("evaporation", Min = 0, Doc = "How fast its volatile part evaporates from a thin film in still room air (20 C, 50 % humidity), micrometres of liquid per second (a measured mass loss rate over the density); with solids the film thins at evaporation / (1 - solids) and leaves its solids as residue.")]
        public double? Evaporation;
        [Field("spacing", Min = 0, Max = 50, Doc = "Particle spacing it asks for, millimetres: 2.5 or less puts it in the fine layer (small amounts of a thick liquid, simulated apart at [Liquid] Fine particle spacing); absent: the scene's.")]
        public double? Spacing;
        [Field("yieldStress", Min = 0, Doc = "Yield stress, Pa (Bingham): a gel or paste does not flow until the stress on it exceeds this. A layer h thick on " +
                                            "a vertical surface stays put while rho g h < yieldStress (1 mm of a water-dense gel: about 10 Pa). Absent: 0.")]
        public double? YieldStress;
        [Field("elasticity", Doc = "Only for gels with an elastic network: { shearModulus, relaxationTime, breakingStress } (design " +
                                   "section 62). Absent: a purely viscous liquid.")]
        public ElasticityModel Elasticity;
        [Field("solids", Min = 0, Max = 1, Doc = "Its non-volatile part as a volume fraction (0 or absent: none, as water): a film of it " +
                                               "h thick leaves solids x h of dry residue when it evaporates (whole milk about 0.1).")]
        public double? Solids;
        [Field("debugColor", Doc = "Its colour in the debug views (linear RGB), not the liquid's own: the debug points coloured by liquid and the skin debug view 15 highlight. Keep the liquids apart.")] public List<double> DebugColor;
        [Field("doc", Doc = "What it is, and where its numbers come from.")] public string Doc;

        public string Name; // the key it was defined under
    }

    [Model(Doc = "How a kind of surface takes liquid (profiles.wetting); materials name one with kksrt.wetting.")]
    public sealed class WettingModel : DataModel
    {
        [Field("label", Doc = "Name shown in the inspector.")] public string Label;
        [Field("basis", Doc = "measured or estimated: where its main values (the contact angles) come from; the source in doc.")]
        public ValueBasis? Basis;
        [Field("contactAngle", Doc = "Water's contact angle on it, degrees: [advancing, receding]. Their difference (hysteresis) holds drops in place.")]
        public List<double> ContactAngle;
        [Field("porosity", Min = 0, Max = 1, Doc = "Fraction of its volume that is open pores (0: none).")] public double? Porosity;
        [Field("capacity", Min = 0, Doc = "Liquid it holds when soaked, litres per square metre (0: it takes up nothing).")] public double? Capacity;
        [Field("sorptivity", Min = 0, Doc = "How fast it soaks liquid up: the Lucas-Washburn sorptivity, millimetres per square root of a second.")]
        public double? Sorptivity;
        [Field("spreadAnisotropy", Min = 0, Doc = "How much faster liquid spreads in it along its texture's u direction than along v (fibres, grain); 1 even.")]
        public double? SpreadAnisotropy;
        [Field("slipLength", Min = 0, Doc = "Navier slip length, micrometres: how far under the surface a liquid sliding on it would reach zero speed. " +
                                           "0 (no slip) for ordinary surfaces; tens of micrometres on superhydrophobic or oil-infused ones, where a liquid " +
                                           "layer slides instead of shearing.")]
        public double? SlipLength;
        [Field("dryRate", Min = 0, Doc = "How fast what it soaked up dries (20 C, 50 % humidity), micrometres of liquid per second.")] public double? DryRate;
        [Field("wetDarkening", Min = 0, Max = 1, Doc = "Optional measured override: its diffuse albedo when soaked, as a fraction of dry. Absent: worked out " +
                                                     "physically from the liquid's ior, the albedo, the porosity and how soaked it is (Jensen et al. 1999, " +
                                                     "Lekner & Dorf 1988).")]
        public double? WetDarkening;
        [Field("wetTransparency", Min = 0, Max = 1, Doc = "How much a thin layer of it lets through when soaked (thin light cotton: much), 0 none.")]
        public double? WetTransparency;
        [Field("filmRoughness", Min = 0, Max = 1, Doc = "Roughness where a liquid film covers it (the film's own surface; near 0).")] public double? FilmRoughness;
        [Field("doc", Doc = "What it is, and where its numbers come from.")] public string Doc;

        public string Name; // the key it was defined under
    }
}
