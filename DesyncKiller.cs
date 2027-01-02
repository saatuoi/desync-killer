// Desync Killer - Windows desktop app
// Game mode: real connection tests and fixes for lag caused by your own PC and Wi-Fi.
// Also simulates network desync between a host and two clients (naive vs fixed)
// and can ping a real server to load your actual latency, jitter and loss.
// Build with build.bat (uses the C# compiler that ships with Windows).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

[assembly: AssemblyTitle("Desync Killer")]
[assembly: AssemblyProduct("Desync Killer")]
[assembly: AssemblyDescription("Connection tests and fixes for gaming, and a network desync simulator")]
[assembly: AssemblyVersion("6.2.0.0")]

class Snap { public int Seq; public double T, Th, W, A, Vm, K2, Vbar, TauD, Vbar2, TauD2, Sv2; public bool Wave, Dec, Dec2; }
class Ev { public double When; public Action Fn; public long N; }

// packets in flight, soonest first: a binary heap, so adding one stays fast even with thousands in flight
class EvQueue
{
    readonly List<Ev> h = new List<Ev>(); long n;
    public int Count { get { return h.Count; } }
    static bool Less(Ev a, Ev b) { return a.When < b.When || (a.When == b.When && a.N < b.N); }
    public void Add(double when, Action fn)
    {
        h.Add(new Ev { When = when, Fn = fn, N = n++ });
        int i = h.Count - 1;
        while (i > 0) { int p = (i - 1) / 2; if (!Less(h[i], h[p])) break; Ev t = h[i]; h[i] = h[p]; h[p] = t; i = p; }
    }
    public double NextWhen { get { return h[0].When; } }
    public Ev Pop()
    {
        Ev top = h[0]; Ev last = h[h.Count - 1]; h.RemoveAt(h.Count - 1);
        if (h.Count > 0)
        {
            h[0] = last; int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < h.Count && Less(h[l], h[m])) m = l;
                if (r < h.Count && Less(h[r], h[m])) m = r;
                if (m == i) break;
                Ev t = h[i]; h[i] = h[m]; h[m] = t; i = m;
            }
        }
        return top;
    }
}
class Sample { public double T, N, F; }
class PingS { public double Rtt, Off, C; }

class Sim
{
    public double Lat = 70, Jit = 30, Loss = 2, Rate = 20, Off = 150, Drift = 4;
    public bool Sync = true, Stale = true, Pred = true, Red = true, Smooth = true;
    public const double W = 2 * Math.PI / 6000; // mean angular speed, rad per ms

    // prediction methods: 0 sine wave, 1 velocity+acceleration, 2 damped, 3 jerk-aware, 4 shape match, 5 average speed, 6 velocity+deceleration,
    // 7 velocity+deceleration V2 (slower, steadier), 8 velocity+deceleration V3 (V2 + capped acceleration),
    // 9 velocity+deceleration V4 (learns how fast this player reacts), 10 adaptive (blend of 0-9)
    public const int NM = 11, ADAPTIVE = 11, V5 = 10;
    public int PredMode = ADAPTIVE;
    public static volatile bool MultiCore = true; // split the Shape match cycle search across all cores
    public static readonly string[] PredNames = { "Sine wave", "Velocity + acceleration", "Damped", "Jerk-aware", "Shape match (any wave)", "Average speed (last 100 ms)", "Velocity + deceleration", "Velocity + deceleration V2 (steady)", "Velocity + deceleration V3 (steady + turns)", "Velocity + deceleration V4 (learns the player)", "Velocity V5 (learns the player + better clock)", "Adaptive (best of all)" };
    public static readonly string[] ShortNames = { "Sine", "Vel+acc", "Damped", "Jerk", "Shape", "Average", "Decel", "Decel V2", "Decel V3", "V4", "V5" };
    public readonly double[] Err = new double[NM]; // recent error of each method, ms of motion
    public int Chosen = 1;
    const double TauD = 150;                       // how fast "Damped" lets acceleration fade, ms

    // movement: the player's speed follows one of these shapes
    public int Move;
    public static volatile double[] MyTable; public static double MyFreq = 1; // the Wave creator's wave, one cycle, values -1..1
    public static readonly string[] MoveNames = { "Smooth (driving)", "Dodging (random chase)", "Sine wave", "Damped sine wave", "Triangle wave",
        "Square wave", "Rectangular wave", "Sawtooth wave", "Pulse (dash bursts)", "Step (holds a speed)", "Complex wave", "Arbitrary (staircase)", "Saatuoi wave", "All waves mixed", "Complex 2", "Chainsaw", "My wave (Wave creator)",
        "Real player (strafing)", "Real player (jumping)", "Real player 2 (strafing)" };
    public const int REALX = 17, REALY = 18, REALX2 = 19;

    // what "Shape match" found in the latest movement
    public bool ShapeOK; public double ShapeP, ShapeCorr; public string ShapeName = "";
    double[] grid; double gridT0, lastFit; const double GD = 10; // speed history, one value per 10 ms

    // real Roblox players, tracked from two gameplay clips (23 s and 6 s): speed left-right and up-down, 60 values a second, in 0.1 studs/s.
    // Normal run speed (16 studs/s) counts as speed 1 here.
    static readonly double[] realX = ParseReal("21,132,218,279,315,326,305,259,205,158,110,76,51,-11,-49,-109,-159,-199,-207,-203,-213,-255,-282,-300,-315,-305,-283,-244,-218,-232,-229,-222,-243,-225,-242,-262,-257,-269,-290,-289,-273,-22" +
        "2,-162,-137,-112,-103,-113,-135,-136,-134,-147,-171,-169,-187,-191,-197,-220,-221,-219,-229,-218,-218,-247,-251,-246,-256,-235,-274,-312,-293,-296,-295,-293,-312,-318,-299,-280,-219,-175,-18" +
        "1,-171,-187,-196,-193,-216,-230,-230,-219,-210,-213,-231,-240,-251,-240,-211,-194,-202,-180,-185,-196,-197,-206,-212,-237,-248,-221,-186,-144,-72,19,71,131,141,160,163,173,198,207,196,187,16" +
        "5,148,148,132,113,77,28,-30,-59,-121,-133,-156,-174,-181,-190,-209,-234,-198,-147,-23,69,178,241,264,251,241,224,211,194,191,210,214,207,213,205,206,211,205,229,223,228,225,226,183,149,70,3," +
        "-63,-80,-56,-13,59,138,208,232,246,231,237,222,214,215,212,214,210,203,218,237,236,225,220,222,177,105,17,-67,-154,-205,-227,-212,-203,-216,-210,-210,-210,-222,-207,-198,-180,-145,-121,-137," +
        "-163,-198,-217,-202,-212,-188,-186,-195,-214,-216,-225,-208,-209,-203,-190,-192,-201,-213,-226,-239,-233,-220,-189,-174,-155,-151,-138,-142,-156,-162,-177,-195,-206,-192,-174,-152,-158,-175," +
        "-185,-191,-199,-186,-168,-156,-139,-133,-112,-104,-94,-87,-69,-61,-63,-53,-23,4,74,140,201,223,213,177,148,101,50,32,-11,-40,-77,-87,-111,-126,-152,-160,-171,-174,-177,-166,-159,-139,-103,-6" +
        "0,-14,11,20,-3,-52,-106,-136,-172,-172,-163,-164,-176,-183,-201,-153,-79,13,116,186,222,234,198,167,146,107,92,75,65,65,57,27,8,-44,-65,-100,-123,-151,-156,-182,-195,-223,-236,-248,-273,-244" +
        ",-245,-261,-293,-340,-447,-512,-519,-434,-305,-211,-122,-72,-108,-154,-156,-127,-78,-19,21,72,123,154,191,207,205,169,128,58,8,-52,-119,-156,-161,-169,-152,-136,-130,-149,-169,-193,-199,-202" +
        ",-233,-221,-204,-191,-202,-194,-207,-205,-209,-210,-221,-224,-227,-148,-42,98,203,262,248,185,127,79,54,13,-7,-40,-44,-79,-96,-136,-160,-216,-276,-317,-318,-358,-397,-386,-336,-230,-135,-27," +
        "49,59,6,-29,-66,-80,-105,-129,-141,-185,-197,-234,-260,-228,-159,-86,5,67,84,83,31,-20,-60,-107,-146,-161,-147,-89,-8,85,146,179,195,189,176,196,210,232,216,197,181,183,156,161,174,159,129,4" +
        "4,-10,-102,-153,-183,-166,-165,-159,-153,-173,-179,-202,-194,-176,-168,-159,-141,-133,-132,-115,-92,-70,-50,-46,-15,16,86,170,214,249,270,262,246,227,222,221,178,100,40,-49,-137,-165,-202,-1" +
        "95,-189,-201,-213,-216,-215,-188,-178,-210,-158,-111,-14,95,199,272,310,296,285,275,243,227,229,241,238,214,162,106,47,28,25,46,43,43,43,43,43,43,43,43,55,55,39,15,-69,-149,-244,-303,-347,-3" +
        "77,-388,-371,-280,-174,-12,122,226,248,249,235,217,208,165,137,115,88,69,40,-22,-68,-132,-168,-179,-175,-158,-138,-149,-173,-188,-191,-190,-190,-185,-164,-170,-159,-134,-82,-12,13,68,106,136" +
        ",139,134,97,82,74,78,112,131,158,174,186,170,151,114,74,17,-16,-15,-11,-24,-51,-61,-96,-151,-185,-208,-222,-223,-195,-155,-120,-98,-71,-22,9,60,105,142,147,129,97,53,108,218,354,481,515,556," +
        "542,560,567,628,618,547,472,427,443,420,393,333,288,223,170,169,157,117,83,26,-12,-86,-139,-185,-207,-272,-300,-364,-414,-487,-516,-482,-415,-341,-243,-122,-71,-26,-8,65,109,154,208,245,185," +
        "196,226,353,487,589,602,620,563,533,585,573,607,561,475,383,342,274,240,212,176,153,106,63,19,-48,-103,-182,-249,-307,-329,-346,-352,-435,-500,-582,-620,-635,-600,-516,-397,-297,-228,-150,-1" +
        "33,-132,-183,-182,-169,-164,-176,-164,-169,-116,-53,37,130,177,186,154,101,17,-41,-111,-143,-154,-151,-149,-147,-126,-113,-65,-52,29,131,284,403,543,621,654,643,574,520,458,406,334,292,263,2" +
        "60,225,182,133,87,7,-61,-94,-91,-168,-205,-297,-343,-392,-433,-463,-426,-452,-468,-486,-540,-556,-600,-556,-446,-293,-183,-75,-84,-101,-150,-171,-176,-176,-158,-153,-167,-174,-154,-137,-109," +
        "-82,-56,-7,44,102,142,150,141,127,110,119,161,196,209,202,193,170,134,120,116,114,126,118,88,36,-28,-71,-78,-72,-31,17,49,77,88,114,130,141,147,134,109,46,-37,-100,-126,-167,-163,-152,-151,-" +
        "143,-150,-138,-123,-110,-105,-108,-136,-144,-153,-147,-121,-92,-63,-55,-62,-45,-21,-10,7,32,33,69,100,137,174,204,203,193,185,162,146,94,61,41,9,-33,-66,-94,-131,-158,-161,-146,-135,-128,-10" +
        "6,-106,-111,-115,-108,-63,-9,59,121,164,180,178,146,139,143,147,160,163,156,148,124,113,115,104,116,113,123,151,166,176,175,177,175,169,125,162,231,322,383,481,525,546,509,486,493,457,414,38" +
        "2,384,331,309,247,216,165,131,106,89,55,34,-5,-41,-79,-97,-132,-157,-207,-275,-316,-332,-285,-207,-113,-45,-8,-30,-78,-99,-126,-126,-145,-154,-163,-164,-168,-177,-95,-24,80,175,265,314,290,2" +
        "31,198,194,167,166,154,132,103,60,32,4,-9,-39,-111,-159,-218,-281,-302,-290,-301,-300,-338,-379,-373,-432,-439,-388,-280,-137,49,155,217,215,160,137,133,148,127,84,27,-11,-38,-54,-69,-61,-58" +
        ",-58,-58,-50,-49,-43,-44,-51,-68,-79,-77,-61,-55,-48,-69,-107,-140,-162,-155,-134,-133,-143,-150,-176,-172,-153,-169,-163,-173,-195,-190,-187,-173,-131,-134,-140,-125,-159,-193,-213,-190,-11" +
        "5,-3,90,176,183,159,118,94,90,91,94,76,56,51,52,24,21,1,-11,-32,-41,-44,-38,-52,-56,-46,-70,-119,-170,-205,-245,-232,-170,-61,46,132,178,203,172,119,89,48,44,87,147,190,198,196,169,145,132,1" +
        "64,184,180,149,154,175,174,179,140,93,-9,-116,-181,-185,-167,-111,-66,-70,-90,-109,-71,-8,90,188,260,272,246,225,193,153,112,95,56,22,-16,-39,-76,-102,-113,-120,-167,-199,-259,-294,-290,-298" +
        ",-313,-334,-349,-349,-324,-346,-333,-346,-396,-373,-268,-112,52,154,217,236,190,116,54,-8,-86,-125,-182,-197,-186,-156,-83,-6,76,114,157,152,159,146,124,115,89,60,4,-35,-85,-140,-165,-187,-1" +
        "91,-172,-176,-163,-162,-155,-157,-137,-127,-94,-86,-98,-93,-96,-76,-71,-57,-48,-66,-93,-121,-144,-158,-155,-157,-152,-138,-122,-130,-159,-166,-189,-203,-199,-146,-52,40,100,152,171,137,110,8" +
        "5,74,78,64,51,51,39,26,20,14,13,5,-15,-35,-63,-110,-139,-161,-195,-219,-234,-221,-221,-241,-232,-173,-102,-15,80,136,150,96,56,30,-5,-42,-56,-76,-108,-144,-180,-213,-237,-214,-181,-149,-132," +
        "-118,-88,-75,-34,13,64,92,134,175,199,191,196,190,184,173,177,196,204,193,182,193,179,165,156,177,190,183,183,189,174,110,33,-6,-74,-128,-168,-159,-165,-179,-182,-150,-138,-157,-146,-131,-10" +
        "5,-89,-55,-27,-1,22,43,61,75"),
        realX2 = ParseReal("128,51,-15,-71,-115,-148,-170,-182,-182,-172,-139,-93,-19,44,95,115,100,97,76,29,-35,-91,-137,-179,-202,-215,-200,-189,-181,-172,-184,-177,-161,-103,-95,-130,-183,-238,-272,-297,-297,-281,-2" +
        "58,-219,-166,-100,-25,19,38,24,-32,-115,-163,-186,-189,-171,-139,-92,-43,6,61,116,152,178,182,189,165,113,49,-19,-66,-105,-88,-33,51,143,233,313,351,348,315,255,196,108,19,-63,-127,-137,-146" +
        ",-170,-207,-243,-271,-256,-211,-143,-66,11,74,113,113,130,123,95,51,-7,-17,-1,25,73,121,150,163,166,171,173,163,147,131,120,123,126,121,114,82,64,49,27,36,65,112,159,194,220,239,241,243,233," +
        "207,156,86,17,-33,-109,-169,-218,-266,-292,-311,-318,-307,-281,-243,-204,-176,-143,-103,-55,-16,4,11,28,32,23,-11,-49,-73,-89,-104,-111,-108,-96,-77,-60,-35,-21,-17,-24,-37,-65,-87,-94,-81,-" +
        "72,-63,-53,-32,-18,-15,-19,-31,-47,-76,-92,-103,-116,-120,-116,-121,-130,-138,-135,-127,-110,-90,-54,-18,12,44,66,83,99,104,113,111,109,107,102,98,95,94,87,68,57,54,58,64,74,84,93,103,107,11" +
        "0,99,82,61,34,10,-12,-25,-24,-29,-30,-25,-16,3,16,21,36,46,61,80,105,132,145,158,163,163,163,163,160,148,135,113,96,78,49,22,-3,-29,-53,-62,-56,-59,-67,-81,-99,-112,-127,-133,-146,-151,-150," +
        "-149,-143,-139,-137,-142,-151,-162,-158,-141,-102,-55,-24,3,46,86,139,177,205,227,229,225,212,198,176,145,114,97,85,83,106,126,125,126,110,94,85,77,82,94,108,126,146,163,167,160,145,128,104," +
        "80,59,34,18,2,-19,-38,-62,-85,-92,-92,-80,-55,-27,6,42,68,90,98,102,100,94,82,75,66,54,52,33,30,28,28,30,36,45,59,76,99"),
        realY = ParseReal("88,-6,-86,-153,-207,-248,-257,-286,-295,-344,-369,-441,-535,-560,-527,-416,-274,-99,8,78,60,43,33,26,26,22,14,9,9,11,11,11,12,11,8,12,18,24,22,18,-8,42,126,211,336,442,457,437,361,314,310,27" +
        "2,247,248,202,143,120,76,68,20,-14,-53,-88,-120,-122,-154,-167,-230,-282,-284,-308,-370,-444,-463,-438,-332,-217,-51,53,58,21,3,10,10,11,11,18,11,0,-10,-16,-15,-8,1,11,16,10,9,9,10,16,10,0,-" +
        "9,-20,-15,-1,17,24,31,27,24,19,12,6,8,1,-6,-4,-9,-14,-18,-12,-12,-10,-19,-28,-36,-39,-31,-14,-7,-12,-11,-11,-16,-15,0,21,25,18,12,5,-3,-10,-13,-6,-8,-19,-10,0,10,17,16,11,0,-11,-16,-12,-17,-" +
        "5,0,-1,-3,-1,-10,-22,-29,-30,-18,-21,-14,-13,-5,-1,9,16,16,9,-1,-10,-13,-2,3,8,9,7,2,-2,-7,-10,-10,-7,-2,4,12,19,25,28,29,30,28,28,28,30,29,27,23,16,10,7,7,15,11,-1,-11,-18,-18,-12,0,11,17,1" +
        "0,10,10,9,9,10,17,11,1,-28,-62,2,96,244,372,430,428,398,341,317,329,299,269,206,149,121,98,66,47,12,-12,-55,-73,-115,-141,-182,-220,-269,-310,-350,-359,-354,-407,-427,-414,-335,-230,-100,2,7" +
        "7,59,23,25,29,27,27,31,31,30,26,32,17,-5,-17,-17,-24,-26,-29,-19,-18,-23,-25,-26,-29,-28,-18,-8,4,7,15,17,20,20,-4,-26,19,99,225,353,457,517,515,435,383,332,281,266,239,232,220,186,144,124,7" +
        "6,57,19,-12,-43,-78,-116,-142,-196,-234,-266,-289,-267,-262,-287,-325,-391,-496,-540,-513,-399,-245,-117,-11,59,46,18,10,12,18,27,27,23,21,19,24,13,3,-15,-25,-34,-32,-27,-21,-20,-19,-7,4,19," +
        "21,16,10,4,-2,2,1,-3,-5,-6,-3,2,0,0,0,0,-16,-16,-9,62,157,275,374,444,452,400,330,266,248,218,206,185,161,124,84,47,33,7,-30,-69,-92,-136,-172,-183,-156,-109,-64,-23,-3,-24,-79,-119,-146,-15" +
        "0,-171,-200,-214,-277,-310,-365,-404,-369,-287,-188,-70,48,96,146,116,105,93,71,52,33,38,33,31,10,-5,-14,-21,-23,-24,-20,-25,-30,-29,-27,-23,-17,-17,-21,-17,-10,-3,-2,5,10,19,26,30,32,27,24," +
        "20,24,28,34,31,21,18,6,-4,-13,-23,-40,-69,-102,-129,-131,-116,-80,-32,-3,19,34,42,50,59,61,57,46,29,21,16,10,14,18,16,17,21,22,24,29,21,10,-24,30,105,235,358,468,530,574,574,577,559,509,483," +
        "457,461,439,390,282,164,40,-7,-32,-10,-1,-1,-1,-1,-1,-1,-1,-1,11,16,-7,-27,-132,-227,-356,-431,-503,-532,-547,-532,-472,-404,-257,-146,-32,8,37,21,2,-4,-41,-58,-101,-132,-161,-209,-261,-287," +
        "-314,-335,-298,-250,-163,-89,-36,-4,16,4,4,7,19,29,31,32,34,46,48,40,36,43,35,18,-7,-26,-64,-108,-126,-110,-80,-49,-19,6,13,-9,-17,-20,-24,-23,-16,5,29,44,50,39,28,19,17,18,28,31,29,31,30,41" +
        ",47,47,40,40,19,-14,-42,-100,-148,-119,-15,129,275,333,397,397,384,378,408,396,345,286,240,242,213,191,138,105,50,8,-7,-17,-50,-69,-112,-142,-184,-221,-237,-230,-265,-280,-319,-367,-410,-416" +
        ",-358,-269,-180,-115,-66,-91,-106,-119,-88,-57,-15,21,33,-10,14,57,165,280,379,405,409,360,325,340,320,338,303,252,191,161,108,85,63,38,16,-9,-31,-56,-96,-126,-165,-208,-241,-241,-239,-243,-" +
        "291,-338,-385,-412,-422,-390,-309,-216,-118,-50,20,42,38,-2,-17,-18,-18,-12,-3,7,10,2,-7,-6,2,11,18,20,18,11,4,0,6,12,6,-4,-14,-20,-27,-53,-21,46,159,255,365,423,450,427,381,345,298,261,215," +
        "189,170,172,150,124,94,64,19,-19,-40,-34,-80,-106,-165,-195,-227,-258,-286,-271,-299,-320,-346,-397,-419,-438,-386,-264,-117,-20,62,63,49,16,1,2,7,7,6,7,2,6,15,23,27,21,19,17,14,13,12,13,8,9" +
        ",18,41,61,75,83,78,65,42,26,14,7,13,2,-13,-30,-41,-37,-21,3,29,29,10,0,-13,-27,-24,-16,-1,8,14,11,-6,-28,-39,-41,-25,4,19,35,37,48,53,47,42,37,29,22,24,24,24,13,2,-7,-17,-14,-10,-26,-48,-65," +
        "-74,-67,-51,-30,-4,13,16,24,29,30,20,11,9,22,26,23,12,1,-15,-19,-14,5,25,33,40,38,32,23,16,6,8,-2,-12,-15,-16,-19,-20,-19,-15,-15,-12,-23,-33,-36,-36,-38,-34,-43,-46,-39,-37,-15,2,8,3,-1,-12" +
        ",-18,-36,-1,67,158,220,295,322,322,288,266,263,235,201,167,157,119,101,66,44,17,-14,-41,-49,-76,-91,-124,-169,-208,-229,-245,-243,-261,-307,-325,-340,-301,-218,-118,-43,10,18,14,9,2,5,5,6,6," +
        "0,-5,-21,37,100,194,282,359,393,365,324,303,309,269,249,201,155,92,45,31,20,6,-14,-52,-80,-116,-159,-178,-180,-202,-206,-240,-279,-284,-348,-385,-375,-323,-239,-119,-36,32,56,19,14,14,25,20," +
        "9,-1,-8,-6,-3,5,15,18,12,7,2,-1,2,4,2,-2,-7,-10,-10,-8,-3,3,7,5,6,6,5,5,5,6,7,12,6,-3,-13,-18,-17,-12,-3,7,11,5,5,10,1,-8,-29,-8,44,148,259,336,346,319,269,227,224,224,231,205,163,122,102,64" +
        ",46,20,-5,-34,-63,-95,-105,-128,-150,-167,-194,-237,-275,-312,-327,-313,-274,-194,-112,-39,2,13,-16,-55,-84,-94,-79,-47,-10,13,23,17,3,-8,-8,-1,-5,-1,-6,-4,1,8,13,18,16,8,-3,-18,-18,-18,-15," +
        "-2,-17,-18,2,58,113,215,297,371,380,368,351,328,292,266,259,222,194,154,128,87,66,47,32,-8,-28,-71,-103,-117,-130,-166,-202,-245,-259,-257,-298,-321,-349,-396,-399,-330,-218,-93,-12,31,54,38" +
        ",5,-12,-12,-12,-4,-13,-20,-14,-2,22,42,58,53,35,8,-7,-13,-21,-26,-25,-21,-22,-18,-8,-7,0,-7,-15,-22,-27,-23,-12,5,6,7,-14,-25,-39,-48,-49,-39,-20,-16,-11,-17,-16,-20,-14,-4,7,12,6,6,6,10,5,-" +
        "3,-12,-32,-26,2,38,124,220,282,323,345,334,310,272,239,225,174,134,118,103,77,56,43,7,-18,-57,-90,-116,-149,-167,-172,-199,-223,-238,-239,-264,-304,-329,-306,-262,-183,-79,-1,36,7,-2,-10,-19" +
        ",-22,-16,-15,-14,-13,-11,-9,-13,-9,-2,6,6,5,13,21,25,23,15,0,-6,-3,10,15,15,10,2,-13,-13,1,10,16,16,10,2,-12,-12,2,11,11,16,20,21,19,17,24,12,-5,-17,-17,-17,-11,-2,11,11,-3,-13,-18,-19,-9,-7" +
        ",-8,-10,-15,-23,-33,-46");
    static double[] ParseReal(string s) { string[] q = s.Split(','); double[] r = new double[q.Length]; for (int i = 0; i < r.Length; i++) r[i] = int.Parse(q[i], CultureInfo.InvariantCulture) / 160.0; return r; }
    static double RealSpeed(double[] v, double t)
    {
        double x = (t * 0.06) % v.Length; int i = (int)x, n = v.Length; double f = x - i;
        double p0 = v[(i + n - 1) % n], p1 = v[i], p2 = v[(i + 1) % n], p3 = v[(i + 2) % n]; // smooth curve through the values
        return W * (p1 + 0.5 * f * (p2 - p0 + f * (2 * p0 - 5 * p1 + 4 * p2 - p3 + f * (3 * (p1 - p2) + p3 - p0))));
    }

    readonly Random rng;
    public double T, Th;
    EvQueue ev; int seq; List<Snap> hist; double nextSend, nextPing;
    public double NvTh; public bool NvOk;
    public Snap Latest; double fxOff, fxC, fxSlope; List<PingS> pings; double corr; double? lastTarget;
    public double Disp; public List<double> Jumps; public List<Sample> Samples;
    List<Snap> recv; double ageEst;
    double curW, curA, dodgeTarget, dodgeUntil, stepLevel, stepUntil;

    // Saatuoi wave: triangle, square, sawtooth, synth, complex, chainsaw in a loop; each shape lasts a random SegMin-SegMax ms
    public const int CUSTOM = 12;
    public static readonly string[] SegNames = { "Triangle", "Square", "Sawtooth", "Synth", "Complex", "Chainsaw" };
    public static readonly string[] SegSpeeds = { "1-10 ms (random)", "10-50 ms (random)", "50-200 ms (random)", "200-1000 ms (random)", "0.1-0.5 ms (random)" };
    static readonly double[,] SegRange = { { 1, 10 }, { 10, 50 }, { 50, 200 }, { 200, 1000 }, { 0.1, 0.5 } };
    public int SegSpeed;                // index into SegRange
    // flip: 0 normal, 1 upside down, 2+ flip back and forth every FlipEvery[i] ms
    public static readonly string[] FlipNames = { "Normal", "Upside down", "Flip every 10 ms", "Flip every 50 ms", "Flip every 250 ms", "Flip every 1 s", "Flip every 3 s" };
    static readonly double[] FlipEvery = { 0, 0, 10, 50, 250, 1000, 3000 };
    public int Flip;
    public bool Flipped(double t) { return Flip == 1 || (Flip >= 2 && ((long)Math.Floor(t / FlipEvery[Flip])) % 2 == 1); }
    public int SegIdx; double segStart, segLen;

    public Sim() : this(Environment.TickCount) { }
    public Sim(int seed) { rng = new Random(seed); Reset(); }
    public Sim CopySettings(int seed)
    {
        Sim c = new Sim(seed)
        {
            Lat = Lat, Jit = Jit, Loss = Loss, Rate = Rate, Off = Off, Drift = Drift, Sync = Sync, Stale = Stale, Pred = Pred, Red = Red, Smooth = Smooth,
            PredMode = PredMode, Move = Move, SegSpeed = SegSpeed, Flip = Flip, Dist = Dist, DriftMode = DriftMode, DriftDir = DriftDir,
            Momentum = Momentum, Bounce = Bounce, Dual = Dual, Small2 = Small2, Small3 = Small3, JumboRate = JumboRate, JumboN = JumboN, MinDelay = MinDelay
        };
        c.Reset();
        return c;
    }

    // dual sender: alongside the normal small packets, a second stream of jumbo packets, each carrying the last JumboN updates
    public bool Dual;                  // the jumbo stream
    // quad sender: small packets 2 and 3 are copies of small packet 1, sent at the same moment. Each copy has its own trip
    // (its own delay, its own chance to get lost), and the fixed client uses whichever arrives first
    public bool Small2, Small3;
    public readonly int[] CopySent = new int[2], CopyLost = new int[2], CopyFirst = new int[2];
    public int Senders { get { return 1 + (Small2 ? 1 : 0) + (Small3 ? 1 : 0) + (Dual ? 1 : 0); } }
    void SendCopy(int c, List<Snap> snaps, double at)
    {
        CopySent[c]++;
        if (Lost()) { CopyLost[c]++; return; }
        At(at + Delay(), () =>
        {
            if (Latest != null && snaps[0].Seq <= Latest.Seq) return; // another sender got this update here first
            CopyFirst[c]++; OnFixed(snaps);
        });
    }
    public double JumboRate = 20;      // jumbo packets per second
    public int JumboN = 50;            // updates per jumbo packet
    public int JumboSent, JumboLost, JumboFirst; // sent, lost, updates that arrived first in a jumbo packet
    List<Snap> hostHist; double nextJumbo;
    public static int JumboBytes(int n) { return 40 + 24 * n; } // header + 24 bytes per update
    public static int Pieces(int bytes) { return (bytes + 1471) / 1472; } // the internet carries about 1500 bytes per packet

    void JumboSend(double at)
    {
        int n = Math.Min(JumboN, hostHist.Count);
        if (n == 0) return;
        List<Snap> snaps = hostHist.GetRange(0, n);
        int bytes = JumboBytes(n), pieces = Pieces(bytes);
        JumboSent++;
        for (int i = 0; i < pieces; i++) if (Lost()) { JumboLost++; return; } // lose one piece, lose the whole packet
        double sendTime = bytes * 8 / 10000.0; // bigger packets take longer to send (10 Mbit/s upload)
        At(at + sendTime + Delay(), () => OnFixed(snaps, true));
    }

    public void Reset()
    {
        T = 0; Th = 0; ev = new EvQueue(); seq = 0; hist = new List<Snap>(); nextSend = 0; nextPing = 0;
        NvTh = 0; NvOk = false; Latest = null; fxOff = 0; pings = new List<PingS>(); corr = 0; lastTarget = null;
        Disp = 0; Jumps = new List<double>(); Samples = new List<Sample>();
        hostHist = new List<Snap>(); nextJumbo = 0; JumboSent = JumboLost = JumboFirst = 0; for (int i = 0; i < 2; i++) CopySent[i] = CopyLost[i] = CopyFirst[i] = 0;
        recv = new List<Snap>(); ageEst = 100; dec2Inv = -1; resp = 150; Array.Clear(respCost, 0, respCost.Length);
        ResetV5(); shownSnap = null;
        for (int i = 0; i < NM; i++) Err[i] = 0;
        curW = W; curA = 0; dodgeTarget = W; dodgeUntil = 0; stepLevel = W; stepUntil = 0; momW = W; momA = 0;
        SegIdx = 0; segStart = 0; segLen = 0;
        ShapeOK = false; ShapeName = ""; grid = null; lastFit = -1e9;
        driftAcc = 0; curDrift = Drift; driftUntil = 0; fxC = 0; fxSlope = 0;
    }

    public static double Omega(double t) { return W * (1 + 0.6 * Math.Sin(t * 0.0013) + 0.35 * Math.Sin(t * 0.0037 + 1)); }
    public double HostW() { return Momentum > 0 ? momW : Move == 0 ? Omega(T) : curW; }
    double HostA() { return Momentum > 0 ? momA : Move == 0 ? (Omega(T + 1) - Omega(T - 1)) / 2 : curA; }

    // momentum: the player is pulled toward the wave's speed like a weight on a spring
    public double Momentum, Bounce;  // 0..1: how heavy (0 = instant, 1 = ~0.4 s to catch up), how springy (0 = settles, 1 = wobbles)
    double momW, momA;

    // the speed each wave shape asks for at time t (one cycle per second unless noted)
    double ShapeTarget(double t)
    {
        double ph = (t / 1000) % 1;
        switch (Move)
        {
            case 2: return W * (0.4 + 1.5 * Math.Sin(2 * Math.PI * ph));
            case 3: { double c = t % 3000; return W * (0.4 + 1.8 * Math.Sin(2 * Math.PI * c / 600) * Math.Exp(-c / 900)); } // fades, restarts every 3 s
            case 4: return W * (0.4 + 1.5 * (1 - 4 * Math.Abs(ph - 0.5)));
            case 5: return W * (0.4 + 1.5 * (ph < 0.5 ? 1 : -1));
            case 6: return W * (0.4 + 1.5 * (ph < 0.3 ? 1 : -0.6));
            case 7: return W * (0.4 + 1.5 * (2 * ph - 1));
            case 8: return W * (ph < 0.12 ? 3.2 : 0.3);
            case 9: return stepLevel;
            case 10: return W * (0.5 + 0.9 * Math.Sin(2 * Math.PI * t / 1000) + 0.5 * Math.Sin(2 * Math.PI * t / 370 + 1) + 0.35 * Math.Sin(2 * Math.PI * t / 230 + 2));
            case 11: return W * (-0.6 + 0.6 * Math.Floor(((t / 1500) % 1) * 5)); // 5-step staircase every 1.5 s
            case 14: return W * (0.4 + 1.5 * (2 * SegShape(4, ph) - 1)); // Complex 2: your three sharp spikes, once per second
            case REALX: return RealSpeed(realX, t);
            case REALY: return RealSpeed(realY, t);
            case REALX2: return RealSpeed(realX2, t);
            case 15: return W * (0.4 + 1.5 * (2 * Math.Min(1, (SegShape(5, ph) - 0.075) / 0.585) - 1)); // Chainsaw: your jagged teeth on a hump, stretched to full height
            case 16: // My wave: the wave made in the Wave creator tab
            {
                double[] tb = MyTable;
                if (tb == null) return W * 0.4;
                double x = ((t * MyFreq / 1000) % 1 + 1) % 1 * tb.Length;
                int i0 = (int)x % tb.Length, i1 = (i0 + 1) % tb.Length;
                return W * (0.4 + 1.5 * (tb[i0] + (tb[i1] - tb[i0]) * (x - Math.Floor(x))));
            }
            default: return Omega(t);
        }
    }

    // height (0 = bottom, 1 = top) of each shape across its own length x = 0..1, as drawn
    public static double SegShape(int k, double x)
    {
        switch (k)
        {
            case 0: return 1 - Math.Abs(2 * x - 1);                                      // triangle: up, then down
            case 1: return 1;                                                            // square: jump up, hold, drop
            case 2: return 0.1 + 0.5 * (x < 0.45 ? x / 0.45 : (1 - x) / 0.55);            // sawtooth: slow rise, slow fall
            case 3: return 0.85 * Math.Sqrt(Math.Max(0, 1 - (2 * x - 1) * (2 * x - 1)));  // synth: round arch
            case 4:                                                                      // complex: three sharp spikes
            {
                double u = (x * 3) % 1, h = new[] { 0.75, 1.0, 0.9 }[Math.Min(2, (int)(x * 3))];
                return 0.05 + h * Math.Pow(1 - Math.Abs(2 * u - 1), 4);
            }
            default:                                                                     // chainsaw: jagged teeth on a hump
            {
                double env = 0.1 + 0.45 * Math.Max(0, 1 - Math.Abs(2 * x - 1.1));
                return env * (0.75 + 0.45 * ((x * 7) % 1));
            }
        }
    }

    // "All waves mixed": every shape at once, each on its own rhythm, then distorted like an overdriven guitar
    public const int MIX = 13;
    public static readonly string[] DistNames = { "None", "Light (soft overdrive)", "Heavy (overdrive + bitcrush)", "Extreme (+ glitches)" };
    public int Dist = 1;
    double mixStep, mixStepUntil, glitchVal, glitchUntil;
    static double Fr(double t, double p) { return ((t / p) % 1 + 1) % 1; }
    double MixValue(double t, double saatuoi) // returns roughly -1..1
    {
        double sum =
              Math.Sin(2 * Math.PI * Fr(t, 1000))                                                 // sine
            + Math.Sin(2 * Math.PI * (t % 3000) / 600) * Math.Exp(-(t % 3000) / 900)             // damped sine
            + (1 - 4 * Math.Abs(Fr(t, 770) - 0.5))                                                // triangle
            + (Fr(t, 1300) < 0.5 ? 1 : -1)                                                        // square
            + (Fr(t + 200, 900) < 0.3 ? 1 : -0.6)                                                 // rectangular
            + (2 * Fr(t, 610) - 1)                                                                // sawtooth
            + (Fr(t, 1700) < 0.12 ? 2.5 : -0.3)                                                   // pulse
            + mixStep                                                                             // step
            + 0.6 * (Math.Sin(2 * Math.PI * t / 370 + 1) + Math.Sin(2 * Math.PI * t / 230 + 2))  // complex
            + (-1 + 0.5 * Math.Floor(Fr(t, 1500) * 5))                                            // staircase
            + (2 * saatuoi - 1);                                                                  // Saatuoi wave
        double m = sum / 4.0;
        switch (Dist)
        {
            case 0: return Math.Max(-1.3, Math.Min(1.3, m));
            case 1: return Math.Tanh(2 * m) / Math.Tanh(2);
            case 2: return Math.Round(Math.Tanh(5 * m) * 3.5) / 3.5;                          // 8 levels
            default:
                if (t < glitchUntil) return glitchVal;                                         // frozen glitch
                if (rng.NextDouble() < 0.002) { glitchVal = rng.NextDouble() * 2 - 1; glitchUntil = t + 5 + rng.NextDouble() * 40; return glitchVal; }
                return Math.Round(Math.Tanh(10 * m) * 1.5) / 1.5;                             // 4 levels
        }
    }

    void StepCustom(double h)
    {
        // move in steps much shorter than the shortest shape: 0.25 ms normally, 0.025 ms when shapes last only 0.1 ms
        double sub = Math.Min(0.25, SegRange[SegSpeed, 0] / 4), tau = Math.Min(0.3, SegRange[SegSpeed, 0] / 5), w0 = curW;
        sub = h / Math.Max(1, Math.Round(h / sub));
        for (double done = 0; done < h - 1e-9; done += sub)
        {
            double tt = T - h + done + sub;
            if (segLen <= 0) { segStart = tt - sub; segLen = NewSegLen(); }
            while (tt >= segStart + segLen) { segStart += segLen; SegIdx = (SegIdx + 1) % 6; segLen = NewSegLen(); }
            double v = SegShape(SegIdx, (tt - segStart) / segLen);
            if (Flipped(tt)) v = 1 - v; // upside down: peaks become dips
            double target = W * (0.4 + 1.5 * (2 * v - 1));
            if (Move == MIX)
            {
                if (tt >= mixStepUntil) { mixStep = new[] { -1.0, -0.2, 0.6, 1.0 }[rng.Next(4)]; mixStepUntil = tt + 500 + rng.NextDouble() * 1000; }
                target = W * (0.4 + 1.5 * MixValue(tt, v));
            }
            curW += (target - curW) * (1 - Math.Exp(-sub / tau));
            Th += curW * sub;
        }
        curA = (curW - w0) / h;
    }
    double NewSegLen() { return SegRange[SegSpeed, 0] + rng.NextDouble() * (SegRange[SegSpeed, 1] - SegRange[SegSpeed, 0]); }

    // clock drift: fixed (the slider), or a new random drift of -60..+60 ms/s every DriftEvery[DriftMode] ms
    public static readonly string[] DriftModeNames = { "Never (use the slider)", "Every 100 ms", "Every 1 s", "Every 5 s" };
    static readonly double[] DriftEvery = { 0, 100, 1000, 5000 };
    public int DriftMode;
    public static readonly string[] DriftDirNames = { "Both ways", "Ahead only (clock runs fast)", "Behind only (clock runs slow)" };
    public int DriftDir;
    public double CurDrift { get { return curDrift; } }
    double driftAcc, curDrift, driftUntil;
    double Clock(double x) { return x + Off + driftAcc; } // the client's clock, read now (x is always the current time)
    public double Delay()
    {
        double g = rng.NextDouble() + rng.NextDouble() + rng.NextDouble();
        g = (g - 1.5) / 0.5;
        return Math.Max(MinDelay, Lat + Math.Abs(g) * Jit);
    }
    // the fastest a packet can arrive; 0.5 ms is about as low as a real network goes, smaller values are test-only
    public static readonly double[] MinDelays = { 0.5, 0.1, 0.05, 0.01, 0 };
    public static readonly string[] MinDelayNames = { "0.5 ms (real-world)", "0.1 ms (test only)", "0.05 ms (test only)", "0.01 ms (test only)", "Instant (impossible)" };
    public const double MinDelayMax = 10; // typed values can be anything from 0 to this
    public double MinDelay = 0.5;
    public bool Lost() { return rng.NextDouble() * 100 < Loss; }
    void At(double when, Action fn) { ev.Add(when, fn); }

    // where snapshot s says the marker will be, age ms later; p is the snapshot before s
    public double Predict(int m, Snap s, Snap p, double age)
    {
        switch (m)
        {
            case 0: // sine: speed swings around its average like a spring, so predict the next swing
                if (!s.Wave) goto default;
                double k = Math.Sqrt(s.K2);
                return s.Th + s.Vm * age + (s.W - s.Vm) * Math.Sin(k * age) / k + s.A * (1 - Math.Cos(k * age)) / s.K2;
            case 2: return s.Th + s.W * age + s.A * TauD * (age - TauD * (1 - Math.Exp(-age / TauD)));
            case 3:
                double j = 0;
                if (p != null && s.T - p.T > 0.5) j = (s.A - p.A) / (s.T - p.T);
                return s.Th + s.W * age + 0.5 * s.A * age * age + j * age * age * age / 6;
            case 4: return PredictShape(s, age);
            case 6: // velocity + deceleration: like friction, speed eases back to the player's normal speed instead of running away
                if (!s.Dec) goto default;
                return s.Th + s.Vbar * age + (s.W - s.Vbar) * s.TauD * (1 - Math.Exp(-age / s.TauD));
            case 7: // velocity + deceleration V2: same idea, with a steadier normal speed and settle time, so the guess changes slowly
                if (!s.Dec2) goto case 6;
                return s.Th + s.Vbar2 * age + (s.W - s.Vbar2) * s.TauD2 * (1 - Math.Exp(-age / s.TauD2));
            case 8: // velocity + deceleration V3: V2's steady friction, plus the current acceleration (speeding up, turning),
                    // which carries on briefly and then fades: speed difference d(t) = (d0 + c*t) * e^(-t/tau), with d'(0) = acceleration
            {
                if (!s.Dec2) goto case 6;
                double tau = s.TauD2, d0 = s.W - s.Vbar2, e = Math.Exp(-age / tau);
                // cap: acceleration may add at most about one typical speed swing (stops spiky waves from throwing it off)
                double amax = s.Sv2 / Math.Min(tau, 200), acc = Math.Max(-amax, Math.Min(amax, s.A));
                double c = acc + d0 / tau;
                return s.Th + s.Vbar2 * age + d0 * tau * (1 - e) + c * tau * tau * (1 - e * (1 + age / tau));
            }
            case 9: // velocity + deceleration V4: a change of speed fades out over the player's own response time, learned from their updates
            {
                double r = resp, acc = s.A;
                // cap: one change can't be bigger than three typical speed swings (stops spiky waves from throwing it off)
                if (s.Dec2) { double amax = 3 * s.Sv2 / Math.Min(r, 200); acc = Math.Max(-amax, Math.Min(amax, acc)); }
                return r > 5000 ? s.Th + s.W * age + 0.5 * acc * age * age : s.Th + s.W * age + acc * r * (age - r * (1 - Math.Exp(-age / r)));
            }
            case V5: return PredictV5(s, age);
            case 5: // average speed over the last ~100 ms: fast wiggles cancel out
            {
                Snap o = null;
                for (int i = recv.Count - 1; i >= 0; i--) if (recv[i].T <= s.T - 100) { o = recv[i]; break; }
                if (o == null && recv.Count > 0 && s.T - recv[0].T >= 30) o = recv[0]; // early on: use the oldest update we have
                if (o == null) o = p;
                if (o == null || s.T - o.T < 0.5) return s.Th + s.W * age;
                return s.Th + (s.Th - o.Th) / (s.T - o.T) * age;
            }
            default: return s.Th + s.W * age + 0.5 * s.A * age * age;
        }
    }

    // shape match: replay the speeds from exactly one cycle ago, whatever the wave's shape
    double PredictShape(Snap s, double age)
    {
        if (!ShapeOK || grid == null || age <= 0) return Predict(1, s, null, age);
        double P = ShapeP, start = s.T - P, v0 = GridV(start);
        int steps = Math.Max(1, (int)Math.Ceiling(age / 5));
        double h = age / steps, sum = 0;
        for (int i = 0; i < steps; i++) sum += GridV(start + ((i + 0.5) * h) % P) * h;
        const double tc = 80; // ease in any difference between the speed now and the speed one cycle ago
        sum += (s.W - v0) * tc * (1 - Math.Exp(-age / tc));
        return s.Th + sum;
    }

    double GridV(double t)
    {
        double x = (t - gridT0) / GD; int i = (int)Math.Floor(x);
        if (i < 0) return grid[0];
        if (i >= grid.Length - 1) return grid[grid.Length - 1];
        return grid[i] + (grid[i + 1] - grid[i]) * (x - i);
    }

    // find the repeating cycle in the last 6 s of speeds (autocorrelation), then name its shape
    void FitShape(Snap s)
    {
        ShapeOK = false;
        if (recv.Count < 8) return;
        double t1 = s.T, t0 = Math.Max(recv[0].T, t1 - 6000);
        if (t1 - t0 < 2000) return;
        int n = (int)((t1 - t0) / GD) + 1, j = 0;
        double[] g = new double[n];
        for (int i = 0; i < n; i++)
        {
            double t = t0 + i * GD;
            while (j < recv.Count - 2 && recv[j + 1].T < t) j++;
            Snap a = recv[j], b = recv[Math.Min(j + 1, recv.Count - 1)];
            double f = b.T > a.T ? Math.Max(0, Math.Min(1, (t - a.T) / (b.T - a.T))) : 0;
            g[i] = a.W + (b.W - a.W) * f;
        }
        double mean = 0; foreach (double v in g) mean += v; mean /= n;
        double[] d = new double[n]; double tot = 0;
        for (int i = 0; i < n; i++) { d[i] = g[i] - mean; tot += d[i] * d[i]; }
        if (tot / n < 0.0025 * W * W) return; // speed barely changes: nothing to match
        int minL = 30, maxL = Math.Min(330, n / 2); // cycles from 0.3 s to 3.3 s
        if (maxL <= minL) return;
        double[] r = new double[maxL + 2]; double best = 0;
        Action<int> lag = L =>
        {
            double num = 0, e1 = 0, e2 = 0;
            for (int i = L; i < n; i++) { num += d[i] * d[i - L]; e1 += d[i] * d[i]; e2 += d[i - L] * d[i - L]; }
            r[L] = num / Math.Sqrt(e1 * e2 + 1e-300);
        };
        if (MultiCore) Parallel.For(minL, maxL + 1, lag); // each cycle length is tested on whichever core is free
        else for (int L = minL; L <= maxL; L++) lag(L);
        for (int L = minL; L <= maxL; L++) if (r[L] > best) best = r[L];
        // a real cycle first drops out of step (half a cycle later) before it lines up again
        int dip = 0;
        for (int L = minL; L <= maxL; L++) if (r[L] < 0.2) { dip = L; break; }
        if (dip == 0) return;
        best = 0;
        for (int L = dip; L <= maxL; L++) if (r[L] > best) best = r[L];
        if (best < 0.7) return;
        int bestL = 0; // the shortest cycle that matches almost as well, so we don't lock onto 2 cycles
        for (int L = dip; L <= maxL; L++)
            if (r[L] >= best * 0.92 && (L == minL || r[L] >= r[L - 1]) && (L == maxL || r[L] >= r[L + 1])) { bestL = L; break; }
        if (bestL == 0) return;
        grid = g; gridT0 = t0; ShapeP = bestL * GD; ShapeCorr = r[bestL]; ShapeOK = true;
        ShapeName = Classify(d, bestL);
    }

    static readonly string[] TplNames = { "Sine wave", "Triangle wave", "Square wave", "Sawtooth wave", "Pulse wave", "Rectangular wave", "Damped sine wave" };
    static double Tpl(int k, double x)
    {
        switch (k)
        {
            case 0: return Math.Sin(2 * Math.PI * x);
            case 1: return 1 - 4 * Math.Abs(x - 0.5);
            case 2: return x < 0.5 ? 1 : -1;
            case 3: return 2 * x - 1;
            case 4: return x < 0.12 ? 1 : 0;
            case 5: return x < 0.3 ? 1 : 0;
            default: return Math.Sin(2 * Math.PI * 5 * x) * Math.Exp(-x * 3.3);
        }
    }
    static double[] Norm(double[] v)
    {
        double m = 0; foreach (double x in v) m += x; m /= v.Length;
        double e = 0; double[] o = new double[v.Length];
        for (int i = 0; i < v.Length; i++) { o[i] = v[i] - m; e += o[i] * o[i]; }
        e = Math.Sqrt(e) + 1e-300; for (int i = 0; i < v.Length; i++) o[i] /= e;
        return o;
    }
    static string Classify(double[] d, int L)
    {
        const int N = 48;
        double[] c = new double[N];
        for (int i = 0; i < N; i++) c[i] = d[d.Length - L + (int)((double)i * L / N)];
        c = Norm(c);
        double best = -1; int bk = 0;
        for (int k = 0; k < TplNames.Length; k++)
        {
            double[] t = new double[N];
            for (int i = 0; i < N; i++) t[i] = Tpl(k, (double)i / N);
            t = Norm(t);
            for (int sh = 0; sh < N; sh++)
            {
                double dot = 0;
                for (int i = 0; i < N; i++) dot += c[i] * t[(i + sh) % N];
                if (dot > best) { best = dot; bk = k; }
            }
        }
        return best >= 0.85 ? TplNames[bk] : "Complex wave";
    }

    // V4: try a range of response times on every new update, and keep the one that would have predicted this player best.
    // The error is counted on a log scale, so a sudden turn nobody could see coming doesn't spoil what was learned.
    static readonly double[] RespTry = { 8, 12, 17, 25, 35, 50, 60, 75, 100, 150, 250, 500, 1e9 };
    readonly double[] respCost = new double[RespTry.Length];
    double resp = 150;
    void FitResponse(Snap s)
    {
        Snap p = Before(s);
        if (p == null || s.T - p.T < 0.5 || s.T - p.T > 250) return;
        double dt = s.T - p.T, keep = Math.Exp(-dt / RespMemory); int best = 0;
        for (int i = 0; i < RespTry.Length; i++)
        {
            double r = RespTry[i], dw = r > 5000 ? p.A * dt : p.A * r * (1 - Math.Exp(-dt / r));
            respCost[i] = respCost[i] * keep + Math.Log(1 + Math.Abs(p.W + dw - s.W) / (0.01 * W));
            if (respCost[i] < respCost[best]) best = i;
        }
        resp = RespTry[best];
    }
    const double RespMemory = 5000; // ms: older updates count less and less

    // ---------- V5 ----------
    // Like V4, it tries many ways this player might react and trusts the ones that have been right. New in V5:
    //  - it's scored on the position it would have drawn, as far ahead as it really has to guess
    //  - it knows how fast this player goes, so it never expects much more than that
    //  - one of its guesses is learned from scratch while you watch: how much this player's speed and acceleration really carry on
    //  - it blends the best few guesses instead of switching between them, which keeps it steady
    static readonly double[] V5R = { 1, 10, 20, 35, 60, 100, 180, 350, 1e9 }; // response times to try, ms
    readonly double[] v5Cost = new double[V5R.Length * 2 + 1]; // the last one is the learned guess
    double v5Lo, v5Hi, v5LoM, v5HiM; // slowest and fastest this player has gone lately, without and with some room to spare
    const double V5Mem = 5000, V5Beta = 1, V5E0 = 4, V5Margin = 0.15, V5Win = 8000, V5LMem = 12000, V5Ridge = 1000;
    double GuessV5(int c, Snap s, double age)
    {
        if (c == V5R.Length * 2) { if (age <= 0) return s.Th + s.W * age; Features(s, age); double y = 0; for (int i = 0; i < LN; i++) y += lb[i] * lx[i]; return s.Th + y * W; }
        double r = V5R[c / 2];
        if (age <= 0) return s.Th + s.W * age;
        if (c % 2 == 0) return r > 5000 ? s.Th + s.W * age + 0.5 * s.A * age * age : s.Th + s.W * age + s.A * r * (age - r * (1 - Math.Exp(-age / r)));
        // same, but the speed stops at this player's own top speed
        double lo = Math.Min(s.W, v5LoM), hi = Math.Max(s.W, v5HiM);
        if (r > 5000)
        {
            double lim = s.A > 0 ? hi : lo, ts = Math.Abs(s.A) > 1e-12 ? (lim - s.W) / s.A : 1e9;
            if (ts >= age) return s.Th + s.W * age + 0.5 * s.A * age * age;
            return s.Th + s.W * ts + 0.5 * s.A * ts * ts + lim * (age - ts);
        }
        double d = Math.Max(lo - s.W, Math.Min(hi - s.W, s.A * r));
        double rr = Math.Abs(s.A) > 1e-12 && Math.Abs(d) > 1e-12 ? d / s.A : r; // same starting acceleration, lower ceiling
        return s.Th + s.W * age + d * (age - rr * (1 - Math.Exp(-age / Math.Max(1, rr))));
    }
    // the learned guess: a small weighted least-squares fit, updated with every new update and slowly forgetting old ones
    const int LN = 9;
    // what it believes before it has learned anything about this player: fitted on the two real players (leaving out half of the first clip as a test)
    static readonly double[] LPrior = { 1.08, -0.32, 0.64, -0.11, 0, -0.05, 0.25, 0.01, 0.03 };
    readonly double[] lx = new double[LN], lb = (double[])LPrior.Clone(), lxy = new double[LN]; readonly double[,] lxx = new double[LN, LN];
    Snap back, backOf;
    void Features(Snap s, double h) // everything in ms of motion
    {
        double H = h / 50, w = s.W / W * h, a = s.A / W * h * h;
        lx[0] = w; lx[1] = w * H; lx[2] = a; lx[3] = a * H; lx[4] = (s.Dec2 ? s.Vbar2 / W : 0) * h * H;
        if (s != backOf) // what the player was doing about 50 ms before this update
        {
            backOf = s; back = null; double best = 26;
            for (int i = recv.Count - 1; i >= 0 && recv[i].T > s.T - 90; i--) { double g = Math.Abs(recv[i].T - (s.T - 50)); if (g < best) { best = g; back = recv[i]; } }
        }
        double w1 = (back != null ? back.W : s.W - s.A * 50) / W * h, a1 = (back != null ? back.A : s.A) / W * h * h;
        lx[5] = w1; lx[6] = w1 * H; lx[7] = a1; lx[8] = a1 * H;
    }
    void LearnLine(Snap q, Snap s, double keep)
    {
        Features(q, s.T - q.T);
        double y = (s.Th - q.Th) / W, p = 0;
        for (int i = 0; i < LN; i++) p += lb[i] * lx[i];
        double e = Math.Abs(p - y), wt = 1 / Math.Max(1, e) / Math.Max(1, (s.T - q.T) / 50); // surprises count less, so one wild turn can't spoil it
        for (int i = 0; i < LN; i++)
        {
            lxy[i] = lxy[i] * keep + wt * lx[i] * y;
            for (int j = 0; j < LN; j++) lxx[i, j] = lxx[i, j] * keep + wt * lx[i] * lx[j];
        }
    }
    void SolveLine() // (XX + ridge) b = XY + ridge * prior, by Gaussian elimination
    {
        double[,] m = new double[LN, LN + 1];
        for (int i = 0; i < LN; i++) { for (int j = 0; j < LN; j++) m[i, j] = lxx[i, j]; m[i, i] += V5Ridge; m[i, LN] = lxy[i] + V5Ridge * LPrior[i]; }
        for (int i = 0; i < LN; i++)
        {
            int b = i; for (int r = i + 1; r < LN; r++) if (Math.Abs(m[r, i]) > Math.Abs(m[b, i])) b = r;
            if (Math.Abs(m[b, i]) < 1e-9) return;
            if (b != i) for (int j = 0; j <= LN; j++) { double x = m[i, j]; m[i, j] = m[b, j]; m[b, j] = x; }
            for (int r = 0; r < LN; r++) if (r != i) { double f = m[r, i] / m[i, i]; for (int j = i; j <= LN; j++) m[r, j] -= f * m[i, j]; }
        }
        for (int i = 0; i < LN; i++) { double v = m[i, LN] / m[i, i]; if (double.IsNaN(v) || double.IsInfinity(v)) return; lb[i] = v; }
    }
    double PredictV5(Snap s, double age)
    {
        double best = double.MaxValue, sum = 0, ws = 0;
        foreach (double c in v5Cost) best = Math.Min(best, c);
        for (int c = 0; c < v5Cost.Length; c++)
        {
            double w = Math.Exp(-V5Beta * (v5Cost[c] - best));
            if (w < 1e-4) continue;
            sum += w * GuessV5(c, s, age); ws += w;
        }
        return sum / ws;
    }
    void ResetV5()
    {
        Array.Clear(v5Cost, 0, v5Cost.Length); Array.Clear(lxx, 0, lxx.Length); Array.Clear(lxy, 0, LN); Array.Copy(LPrior, lb, LN); back = backOf = null;
        v5Lo = v5Hi = v5LoM = v5HiM = 0; v5Fwd.Clear(); v5Back.Clear(); v5Clock = false;
    }
    void LearnV5(Snap s)
    {
        Snap q = null; double gap = 1e9;
        for (int i = recv.Count - 1; i >= 0; i--)
        {
            Snap r = recv[i]; if (r.T >= s.T) continue;
            double g = Math.Abs(s.T - ageEst - r.T);
            if (g < gap) { gap = g; q = r; }
            if (r.T < s.T - ageEst - 200) break;
        }
        Snap p = Before(s); double dt = p != null ? Math.Max(0, Math.Min(250, s.T - p.T)) : 50;
        if (q != null)
        {
            double keep = Math.Exp(-dt / V5Mem), h = s.T - q.T;
            for (int c = 0; c < v5Cost.Length; c++) v5Cost[c] = v5Cost[c] * keep + Math.Log(1 + Math.Abs(GuessV5(c, q, h) - s.Th) / (V5E0 * W));
            // learn from a few older updates around that distance
            double kp = Math.Exp(-dt / V5LMem); int used = 0; double lastT = s.T, gapT = Math.Max(10, ageEst / 3);
            for (int i = recv.Count - 1; i >= 0 && used < 4; i--)
            {
                Snap r = recv[i]; double hh = s.T - r.T;
                if (hh <= 0 || lastT - r.T < gapT) continue;
                if (hh > ageEst * 1.8 + 20) break;
                LearnLine(r, s, used == 0 ? kp : 1); lastT = r.T; used++;
            }
            if (used > 0) SolveLine();
        }
        double dk = Math.Exp(-dt / 4000), mid = (v5Lo + v5Hi) / 2; // slowly forget old extremes
        v5Lo = Math.Min(s.W, mid + (v5Lo - mid) * dk); v5Hi = Math.Max(s.W, mid + (v5Hi - mid) * dk);
        double m = V5Margin * (v5Hi - v5Lo); v5LoM = v5Lo - m; v5HiM = v5Hi + m;
    }

    // V5's clock: every update and ping that arrives sets a limit on how far apart the clocks can be, because nothing arrives
    // before it was sent. The quickest trips each way squeeze it from both sides, and a line through them follows the drift.
    readonly List<double[]> v5Fwd = new List<double[]>(), v5Back = new List<double[]>(); // { client time, host time - client time }
    double v5Off, v5Slope, v5At; bool v5Clock;
    void NoteTrip(List<double[]> list, double c, double off, bool wantMax)
    {
        if (list.Count > 0 && c - list[list.Count - 1][0] < 15) // one per 15 ms is plenty: keep the quicker trip
        {
            double[] l = list[list.Count - 1];
            if (wantMax ? off > l[1] : off < l[1]) { l[0] = c; l[1] = off; }
            return;
        }
        list.Add(new[] { c, off });
        while (list[0][0] < c - V5Win) list.RemoveAt(0);
    }
    void FitClockV5()
    {
        v5Clock = false;
        double now = Clock(T);
        foreach (double win in new[] { V5Win, V5Win / 2, V5Win / 4 }) // a long look back is more precise, a short one copes with drift that changes
            if (FitLineV5(now, win)) { v5Clock = true; return; }
        // no straight line fits: the drift keeps changing, so leave it to the normal clock sync
    }
    bool FitLineV5(double now, double win)
    {
        int b0 = 0, f0 = 0;
        while (b0 < v5Back.Count && v5Back[b0][0] < now - win) b0++;
        while (f0 < v5Fwd.Count && v5Fwd[f0][0] < now - win) f0++;
        int nb = v5Back.Count - b0, nf = v5Fwd.Count - f0;
        if (nf < 2 || nb < 8 || v5Back[v5Back.Count - 1][0] - v5Back[b0][0] < 1500) return false;
        double bestK = 0, bestC = double.MaxValue, bestMx = 0, bestMean = 0;
        for (int pass = 0; pass < 2; pass++) // coarse, then fine
        {
            double lo = pass == 0 ? -0.07 : bestK - 0.002, hi = pass == 0 ? 0.07 : bestK + 0.002, st = pass == 0 ? 0.002 : 0.0002;
            for (double k = lo; k <= hi + 1e-9; k += st)
            {
                double mx = double.MinValue, sum = 0, mn = double.MaxValue, sf = 0;
                for (int i = b0; i < v5Back.Count; i++) { double[] b = v5Back[i]; double v = b[1] - k * (b[0] - now); if (v > mx) mx = v; sum += v; }
                for (int i = f0; i < v5Fwd.Count; i++) { double[] f = v5Fwd[i]; double v = f[1] - k * (f[0] - now); if (v < mn) mn = v; sf += v; }
                double cost = (mx - sum / nb) + (sf / nf - mn) * 0.5;
                if (cost < bestC) { bestC = cost; bestK = k; v5Off = (mx + mn) / 2; bestMx = mx; bestMean = mx - sum / nb; }
            }
        }
        // a good line is touched by quick trips all the way along; if one stretch stays well away from it, the drift changed
        double seg = win / 4, tol = 0.6 + bestMean * 0.5;
        for (int g = 0; g < 4; g++)
        {
            double top = double.MinValue; int n = 0;
            for (int i = b0; i < v5Back.Count; i++)
            {
                double[] b = v5Back[i]; double a = now - b[0];
                if (a < g * seg || a >= (g + 1) * seg) continue;
                top = Math.Max(top, b[1] - bestK * (b[0] - now)); n++;
            }
            if (n >= 5 && bestMx - top > tol) return false;
        }
        v5Slope = bestK; v5At = now;
        return true;
    }

    // V2 deceleration fit: the player's normal speed over 4 s (instead of 2 s), and a settle time that is fitted
    // over 4 s and then blended slowly from update to update, so the prediction stays steady instead of jumping around
    double dec2Inv = -1;
    void FitDecel2(Snap s)
    {
        s.Dec2 = false;
        double vm = 0; int n = 0, first = recv.Count;
        for (int i = recv.Count - 1; i >= 0 && recv[i].T > s.T - 4000; i--) { if (recv[i].T <= s.T) { vm += recv[i].W; n++; } first = i; }
        if (n < 10) return;
        vm /= n;
        double sad = 0, sdd = 0; int nd = 0;
        for (int ri = first; ri < recv.Count; ri++) { Snap r = recv[ri]; if (r.T > s.T) continue; double dd = r.W - vm; sad += r.A * dd; sdd += dd * dd; nd++; }
        s.Sv2 = Math.Sqrt(sdd / Math.Max(1, nd)); // how much speed usually varies (used by V3 to cap acceleration)
        double inv = sdd > 1e-12 ? -sad / sdd : 1.0 / 300;
        inv = Math.Max(1.0 / 3000, Math.Min(1.0 / 60, inv)); // settle time between 60 ms and 3 s
        dec2Inv = dec2Inv < 0 ? inv : dec2Inv * 0.92 + inv * 0.08; // steady: each update moves it only a little
        s.Vbar2 = vm; s.TauD2 = 1 / dec2Inv; s.Dec2 = true;
    }

    // sine fit: average speed, and how fast speed swings around it (jerk = -k^2 * (speed - average))
    void FitWave(Snap s)
    {
        FitResponse(s);
        FitDecel2(s);
        LearnV5(s);
        double vm = 0; int n = 0, first = recv.Count;
        for (int i = recv.Count - 1; i >= 0 && recv[i].T > s.T - 2000; i--) { if (recv[i].T <= s.T) { vm += recv[i].W; n++; } first = i; }
        s.Wave = false; s.Dec = false;
        if (n < 6) return;
        vm /= n;
        // deceleration fit: how fast does speed fall back to normal? (acceleration = -(speed - normal) / settle time)
        {
            double sad = 0, sdd = 0;
            for (int ri = first; ri < recv.Count; ri++) { Snap r = recv[ri]; if (r.T > s.T) continue; double dd = r.W - vm; sad += r.A * dd; sdd += dd * dd; }
            double inv = sdd > 1e-12 ? -sad / sdd : 0;   // 1 / settle time
            s.Vbar = vm; s.TauD = inv > 1e-9 ? Math.Max(30, Math.Min(2000, 1 / inv)) : 300; s.Dec = true;
        }
        double num = 0, den = 0; Snap prev = null;
        for (int ri = first; ri < recv.Count; ri++)
        {
            Snap r = recv[ri];
            if (r.T <= s.T && r.T > s.T - 2000)
            {
                if (prev != null && r.T - prev.T > 0.5)
                {
                    double jerk = (r.A - prev.A) / (r.T - prev.T), d = (r.W + prev.W) / 2 - vm;
                    num += jerk * d; den += d * d;
                }
                prev = r;
            }
        }
        if (den <= 1e-12) return;
        double k2 = -num / den;
        const double kMin = 2 * Math.PI / 20000, kMax = 2 * Math.PI / 400;
        if (k2 < kMin * kMin) return;
        s.Vm = vm; s.K2 = Math.Min(k2, kMax * kMax); s.Wave = true;
    }

    Snap Before(Snap s)
    {
        for (int i = recv.Count - 1; i >= 0 && i >= recv.Count - 8; i--)
        {
            if (recv[i] == s) return i > 0 ? recv[i - 1] : null;
            if (recv[i].Seq < s.Seq) return recv[i];
        }
        int k = recv.IndexOf(s);
        return k > 0 ? recv[k - 1] : null;
    }

    // score every method: predict from an older update to the newest one, about as far ahead as we really predict
    void Score(Snap s)
    {
        Snap q = null; double bestGap = double.MaxValue;
        for (int i = recv.Count - 1; i >= 0; i--)
        {
            Snap r = recv[i];
            if (r.T >= s.T) continue;
            double gap = Math.Abs(s.T - ageEst - r.T);
            if (gap < bestGap) { bestGap = gap; q = r; }
            if (r.T < s.T - ageEst - 200) break;
        }
        if (q == null) return;
        Snap qp = Before(q);
        double h = s.T - q.T;
        for (int m = 0; m < NM; m++)
        {
            double e = Math.Abs(Predict(m, q, qp, h) - s.Th) / W;
            Err[m] = Err[m] == 0 ? e : Err[m] * 0.95 + e * 0.05;
        }
    }

    void OnFixed(List<Snap> snaps) { OnFixed(snaps, false); }
    void OnFixed(List<Snap> snaps, bool jumbo)
    {
        int n = Red || jumbo ? snaps.Count : 1;
        if (!jumbo) { double cl = Clock(T) - (T - arrT); NoteTrip(v5Back, cl, snaps[0].T - cl, true); }
        for (int i = n - 1; i >= 0; i--) // oldest first, newest last
        {
            Snap s = snaps[i];
            if (Stale && Latest != null && s.Seq <= Latest.Seq) continue;
            Latest = s;
            // at very high send rates, keep at most one update per 2 ms in the history (the fits don't need more)
            if (recv.Count > 0 && s.Seq > recv[recv.Count - 1].Seq && s.T - recv[recv.Count - 1].T < 2)
            {
                Snap lr = recv[recv.Count - 1];
                s.Wave = lr.Wave; s.Vm = lr.Vm; s.K2 = lr.K2; s.Dec = lr.Dec; s.Vbar = lr.Vbar; s.TauD = lr.TauD; // reuse the latest fits
                s.Dec2 = lr.Dec2; s.Vbar2 = lr.Vbar2; s.TauD2 = lr.TauD2; s.Sv2 = lr.Sv2;
                continue;
            }
            if (jumbo && (Latest == null || s.Seq >= Latest.Seq) && !recv.Exists(x => x.Seq == s.Seq)) JumboFirst++;
            if (!recv.Exists(x => x.Seq == s.Seq))
            {
                int k = recv.Count;
                while (k > 0 && recv[k - 1].Seq > s.Seq) k--;
                recv.Insert(k, s);
                while (recv.Count > 4000 || (recv.Count > 0 && recv[0].T < recv[recv.Count - 1].T - 6500)) recv.RemoveAt(0);
                FitWave(s);
                if (recv.IndexOf(s) == recv.Count - 1)
                {
                    if (T - lastFit >= 100) { lastFit = T; FitShape(s); }
                    Score(s);
                }
            }
        }
    }

    // at very high send rates several updates go out within one 2 ms step, so each is stamped with its exact send time
    void HostSend(double at)
    {
        Snap s = new Snap { Seq = ++seq, T = at, Th = Th - HostW() * (T - at), W = HostW(), A = HostA() };
        hist.Insert(0, s);
        hostHist.Insert(0, s); if (hostHist.Count > 256) hostHist.RemoveAt(256);
        if (hist.Count > 3) hist.RemoveAt(3);
        List<Snap> snaps = new List<Snap>(hist);
        if (Small2) SendCopy(0, snaps, at);
        if (Small3) SendCopy(1, snaps, at);
        if (Lost()) return;
        At(at + Delay(), () => { NvTh = snaps[0].Th; NvOk = true; OnFixed(snaps); });
    }

    void DoPing()
    {
        double c1 = Clock(T);
        if (Lost()) return;
        At(T + Delay(), () =>
        {
            double hostT = T, hostAt = arrT;
            if (Lost()) return;
            At(T + Delay(), () =>
            {
                double c2 = Clock(T);
                NoteTrip(v5Fwd, c1, hostAt - c1, false); if (PredMode >= V5) FitClockV5();
                pings.Add(new PingS { Rtt = c2 - c1, Off = hostT - (c1 + c2) / 2, C = (c1 + c2) / 2 });
                if (pings.Count > 8) pings.RemoveAt(0);
                PingS best = pings[0];
                foreach (PingS p in pings) if (p.Rtt < best.Rtt) best = p;
                fxOff = best.Off; fxC = best.C;
                // also measure how fast the clocks are drifting apart (weighted line through the recent pings; quick pings count most)
                double sw0 = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
                foreach (PingS p in pings)
                {
                    double wt = 1 / Math.Pow(p.Rtt - best.Rtt + 5, 2);
                    sw0 += wt; sx += wt * p.C; sy += wt * p.Off; sxx += wt * p.C * p.C; sxy += wt * p.C * p.Off;
                }
                double den = sw0 * sxx - sx * sx;
                fxSlope = 0;
                if (pings.Count >= 3 && den > 1e-9)
                {
                    double bsl = (sw0 * sxy - sx * sy) / den, asl = (sy - bsl * sx) / sw0, mx = sx / sw0, res = 0, sxxc = 0;
                    foreach (PingS p in pings)
                    {
                        double wt = 1 / Math.Pow(p.Rtt - best.Rtt + 5, 2), r = p.Off - (asl + bsl * p.C);
                        res += wt * r * r; sxxc += wt * (p.C - mx) * (p.C - mx);
                    }
                    double varB = (res / sw0) / Math.Max(1e-9, sxxc / sw0) / Math.Max(1, pings.Count - 2);
                    double trust = bsl * bsl + varB > 1e-18 ? bsl * bsl / (bsl * bsl + varB) : 0; // identical pings (no jitter) would give 0/0
                    fxSlope = Math.Max(-0.1, Math.Min(0.1, trust * bsl)); // trust the drift only as much as the pings support it
                    if (double.IsNaN(fxSlope) || double.IsInfinity(fxSlope)) fxSlope = 0;
                }
            });
        });
    }

    public void Step(double h)
    {
        T += h;
        if (DriftMode == 0) curDrift = Drift;
        else if (T >= driftUntil)
        {
            double r = rng.NextDouble();
            curDrift = DriftDir == 1 ? r * 60 : DriftDir == 2 ? -r * 60 : (2 * r - 1) * 60;
            driftUntil = T + DriftEvery[DriftMode];
        }
        driftAcc += curDrift * h / 1000;
        double th0 = Th;
        if (Move == 0) Th += Omega(T) * h;
        else if (Move == CUSTOM || Move == MIX) StepCustom(h);
        else if (Move == REALX || Move == REALY || Move == REALX2) { double nw = ShapeTarget(T); curA = (nw - curW) / h; curW = nw; Th += curW * h; }
        else
        {
            double target, tau = Move == 14 || Move == 15 || Move == 16 ? 5 : 25; // speeds can't change instantly, so sharp corners get slightly rounded (less for your hand-drawn waves)
            if (Move == 1)
            {
                if (T >= dodgeUntil) // new move: sprint, slow down, or cut back the other way
                {
                    double r = rng.NextDouble();
                    dodgeTarget = r < 0.3 ? -W * (0.6 + rng.NextDouble() * 0.8) : W * (0.3 + rng.NextDouble() * 1.9);
                    dodgeUntil = T + 250 + rng.NextDouble() * 550;
                }
                target = dodgeTarget; tau = 60;
            }
            else
            {
                if (Move == 9 && T >= stepUntil)
                {
                    double[] lv = { -1, 0.2, 1, 2 };
                    stepLevel = W * lv[rng.Next(lv.Length)];
                    stepUntil = T + 500 + rng.NextDouble() * 1000;
                }
                target = ShapeTarget(T);
            }
            double nw = curW + (target - curW) * (1 - Math.Exp(-h / tau));
            curA = (nw - curW) / h; curW = nw;
            Th += curW * h;
        }
        if (Momentum > 0)
        {
            double waveW = (Th - th0) / h; Th = th0;          // the speed the wave asks for this step
            double tauM = 10 + Momentum * 390;                  // time to get ~63% of the way to a new speed, ms (0.4 s at 100%)
            double zeta = 1 - 0.7 * Bounce, wn = 2.15 / tauM;   // zeta 1 = no overshoot, 0.3 = springy (about a third of overshoot)
            int sub = 4; double hs = h / sub;
            for (int i = 0; i < sub; i++)
            {
                momA += (wn * wn * (waveW - momW) - 2 * zeta * wn * momA) * hs;
                momW += momA * hs;
                Th += momW * hs;
            }
        }
        else { momW = HostW(); momA = 0; }
        while (T >= nextSend) { HostSend(nextSend); nextSend += 1000 / Rate; }
        while (Dual && T >= nextJumbo) { JumboSend(nextJumbo); nextJumbo += 1000 / JumboRate; }
        if (!Dual) nextJumbo = T;
        while (T >= nextPing) { DoPing(); nextPing += 500; }
        while (ev.Count > 0 && ev.NextWhen <= T) { arrT = ev.NextWhen; ev.Pop().Fn(); }
    }
    double arrT; // the exact moment the packet being handled arrived

    double nowEst; Snap shownSnap;
    double? FixedTarget()
    {
        Snap s = Latest;
        if (s == null) return null;
        if (!Pred) return s.Th;
        if (Sync && pings.Count == 0) return s.Th; // clocks not synced yet: we don't know how old updates are, so don't guess
        double cNow = Clock(T), hostNow = cNow + (Sync ? fxOff + fxSlope * (cNow - fxC) : 0);
        if (Sync && PredMode >= V5 && v5Clock) hostNow = cNow + v5Off + v5Slope * (cNow - v5At);
        nowEst = hostNow;
        double age = Math.Max(-200, Math.Min(hostNow - s.T, 3000));
        if (age > 0) ageEst = ageEst * 0.995 + age * 0.005;
        return Guess(s, age);
    }

    // where the chosen method thinks the player is, "age" ms after update s
    double Guess(Snap s, double age)
    {
        if (!Pred) return s.Th;
        Snap b = Before(s);
        if (PredMode != ADAPTIVE || Err[0] == 0) { Chosen = PredMode == ADAPTIVE ? 5 : PredMode; return Predict(Chosen, s, b, age); } // until scored, start with the safest method
        // adaptive: blend all methods, each weighted by how accurate it has been lately
        double sum = 0, wsum = 0, best = 0; int bi = 1;
        for (int i = 0; i < NM; i++)
        {
            double w = 1 / (Err[i] * Err[i] + 0.01); w *= w; // squared: trust the best ones clearly more
            sum += w * Predict(i, s, b, age); wsum += w;
            if (w > best) { best = w; bi = i; }
        }
        Chosen = bi;
        return sum / wsum;
    }

    public void Frame(double dt)
    {
        double? target = FixedTarget();
        if (target.HasValue && (double.IsNaN(target.Value) || double.IsInfinity(target.Value))) target = lastTarget; // safety: skip an invalid prediction
        if (target.HasValue)
        {
            if (lastTarget.HasValue)
            {
                // how much the newest update changed our mind: the new guess for right now, minus what the previous update would have said
                double extra = shownSnap != null && Latest != shownSnap ? target.Value - Guess(shownSnap, nowEst - shownSnap.T) : 0;
                if (Math.Abs(extra) > W * 15) { Jumps.Add(T); if (Smooth) corr -= extra; }
            }
            lastTarget = target; shownSnap = Latest;
            corr *= Smooth ? Math.Exp(-dt / (PredMode >= V5 ? 8 : 100)) : 0; // V5 and Adaptive catch up sooner
            Disp = target.Value + corr;
        }
        if (double.IsNaN(Disp) || double.IsInfinity(Disp)) { Disp = Latest != null ? Latest.Th : Th; corr = 0; lastTarget = null; }
        if (NvOk || Latest != null)
            Samples.Add(new Sample { T = T, N = Math.Abs(NvTh - Th) / W, F = Math.Abs(Disp - Th) / W });
        while (Samples.Count > 0 && Samples[0].T < T - 15000) Samples.RemoveAt(0);
        while (Jumps.Count > 0 && Jumps[0] < T - 10000) Jumps.RemoveAt(0);
    }
}

// ---------- Me vs Server: client prediction, server authority, reconciliation ----------
class Inp { public int Seq; public double Dx, Dy, Dt; public bool Dash; }
class SrvState { public double X, Y; public int Ack; }

class MvS
{
    public const double AW = 800, AH = 500, Speed = 0.24; // arena units, units per ms
    const double InDt = 1000.0 / 60;
    readonly Sim p; readonly Random rng = new Random();
    EvQueue ev;
    public double T;
    public double Cx, Cy, VisX, VisY;          // client predicted position + visual smoothing offset
    public double Sx, Sy; int sLast;           // server's authoritative copy of you
    SortedDictionary<int, Inp> pending; double gapSince;
    List<Inp> hist, sent; int seq, cliAck;
    double nextIn, nextState, dashUntil, botUntil, botDx, botDy;
    public bool Reconcile = true, InRed = true, Smooth = true, Auto = true;
    public int Copies = 3;                    // how many recent inputs each packet carries
    public double KDx, KDy; public bool KDash, Manual;
    public int Dropped;
    public List<double[]> Pulls;               // {time, size}
    public List<double[]> Gaps;                // {time, gap}
    public double FlashT = -1e9, FX0, FY0, FX1, FY1;

    public MvS(Sim p) { this.p = p; Reset(); }

    public void Reset()
    {
        ev = new EvQueue(); T = 0;
        Cx = Sx = AW / 2; Cy = Sy = AH / 2; VisX = VisY = 0; sLast = 0;
        pending = new SortedDictionary<int, Inp>(); gapSince = -1;
        hist = new List<Inp>(); sent = new List<Inp>(); seq = 0; cliAck = -1;
        nextIn = nextState = dashUntil = botUntil = 0; botDx = botDy = 0;
        Dropped = 0; Pulls = new List<double[]>(); Gaps = new List<double[]>(); FlashT = -1e9;
    }

    void At(double when, Action fn) { ev.Add(when, fn); }

    static void Apply(ref double x, ref double y, Inp i)
    {
        double sp = Speed * (i.Dash ? 3 : 1);
        x = Math.Max(20, Math.Min(AW - 20, x + i.Dx * sp * i.Dt));
        y = Math.Max(20, Math.Min(AH - 20, y + i.Dy * sp * i.Dt));
    }

    void InputTick()
    {
        double dx = 0, dy = 0; bool dashEdge = false;
        if (Manual) { dx = KDx; dy = KDy; dashEdge = KDash; KDash = false; }
        else if (Auto)
        {
            if (T >= botUntil)
            {
                int d = rng.Next(9);
                botDx = d < 8 ? Math.Cos(d * Math.PI / 4) : 0; botDy = d < 8 ? Math.Sin(d * Math.PI / 4) : 0;
                if (Cx < 120) botDx = Math.Abs(botDx); if (Cx > AW - 120) botDx = -Math.Abs(botDx);
                if (Cy < 100) botDy = Math.Abs(botDy); if (Cy > AH - 100) botDy = -Math.Abs(botDy);
                botUntil = T + 350 + rng.NextDouble() * 750;
                dashEdge = rng.NextDouble() < 0.3;
            }
            dx = botDx; dy = botDy;
        }
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len > 0) { dx /= len; dy /= len; }
        if (dashEdge) dashUntil = T + 150;
        Inp inp = new Inp { Seq = ++seq, Dx = dx, Dy = dy, Dt = InDt, Dash = T < dashUntil };
        Apply(ref Cx, ref Cy, inp);
        hist.Add(inp);
        sent.Add(inp); while (sent.Count > Math.Max(1, Copies)) sent.RemoveAt(0);
        List<Inp> pk = InRed ? new List<Inp>(sent) : new List<Inp> { inp };
        if (p.Lost()) return;
        At(T + p.Delay(), () =>
        {
            foreach (Inp i in pk)
                if (i.Seq > sLast && !pending.ContainsKey(i.Seq)) pending[i.Seq] = i;
        });
    }

    void ServerProcess()
    {
        while (true)
        {
            Inp next;
            if (pending.TryGetValue(sLast + 1, out next))
            {
                pending.Remove(sLast + 1); Apply(ref Sx, ref Sy, next); sLast++; gapSince = -1; continue;
            }
            if (pending.Count == 0) break;
            if (gapSince < 0) gapSince = T;
            if (T - gapSince > 60) // server stops waiting for missing inputs: those moves are lost
            {
                int mn = 0; foreach (int k in pending.Keys) { mn = k; break; }
                Dropped += mn - sLast - 1; sLast = mn - 1; gapSince = -1; continue;
            }
            break;
        }
    }

    void SendState()
    {
        SrvState st = new SrvState { X = Sx, Y = Sy, Ack = sLast };
        if (p.Lost()) return;
        At(T + p.Delay(), () => ClientRecv(st));
    }

    void ClientRecv(SrvState st)
    {
        if (st.Ack < cliAck) return; // older than what we already have
        cliAck = st.Ack;
        double ox = Cx + VisX, oy = Cy + VisY, nx = st.X, ny = st.Y;
        hist.RemoveAll(i => i.Seq <= st.Ack);
        if (Reconcile) foreach (Inp i in hist) Apply(ref nx, ref ny, i);
        Cx = nx; Cy = ny;
        double dx = ox - Cx, dy = oy - Cy, mag = Math.Sqrt(dx * dx + dy * dy);
        if (mag > 18) { Pulls.Add(new[] { T, mag }); FlashT = T; FX0 = ox; FY0 = oy; FX1 = Cx; FY1 = Cy; }
        if (Smooth) { VisX = dx; VisY = dy; } else { VisX = VisY = 0; }
    }

    public void Step(double h)
    {
        T += h;
        while (T >= nextIn) { InputTick(); nextIn += InDt; }
        ServerProcess();
        while (T >= nextState) { SendState(); nextState += 1000 / p.Rate; }
        while (ev.Count > 0 && ev.NextWhen <= T) ev.Pop().Fn();
    }

    public void Frame(double dt)
    {
        double k = Smooth ? Math.Exp(-dt / 120) : 0;
        VisX *= k; VisY *= k;
        double gx = Cx + VisX - Sx, gy = Cy + VisY - Sy;
        Gaps.Add(new[] { T, Math.Sqrt(gx * gx + gy * gy) });
        while (Gaps.Count > 0 && Gaps[0][0] < T - 10000) Gaps.RemoveAt(0);
        while (Pulls.Count > 0 && Pulls[0][0] < T - 60000) Pulls.RemoveAt(0);
    }
}

// ---------- Rubber-band check: long real ping monitor ----------
class RBCheck
{
    public readonly List<double> Rtt = new List<double>(); // rolling window, -1 = lost
    public volatile bool Running;
    public int Total;            // samples planned, 0 = until stopped
    public int Window = 2400;    // samples kept for the graph and stats
    public int IntervalMs = 250;
    public int Done, Lost, Bursts;
    public volatile int BurstEvents;
    public double LastRtt = -1;
    public string Host = "", LogPath;
    public DateTime Started;
    public readonly object Lk = new object();

    public void Start(string host, int seconds, int intervalMs, string logPath, Action done)
    {
        lock (Lk) Rtt.Clear();
        Host = host; IntervalMs = intervalMs; Total = seconds > 0 ? seconds * 1000 / intervalMs : 0;
        Window = Total > 0 ? Total : 600;
        Done = Lost = Bursts = 0; LastRtt = -1; LogPath = logPath; Started = DateTime.Now; Running = true;
        Thread th = new Thread(() =>
        {
            StreamWriter log = null;
            try
            {
                if (LogPath != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                    bool fresh = !File.Exists(LogPath);
                    log = new StreamWriter(LogPath, true); log.AutoFlush = true;
                    if (fresh) log.WriteLine("time,server,ping_ms");
                }
            }
            catch { log = null; }
            int run = 0;
            using (Ping p = new Ping())
            {
                Stopwatch w = Stopwatch.StartNew();
                for (int i = 0; (Total == 0 || i < Total) && Running; i++)
                {
                    double r = -1;
                    try { PingReply rep = p.Send(Host, 1000); if (rep.Status == IPStatus.Success) r = rep.RoundtripTime; } catch { }
                    lock (Lk)
                    {
                        Rtt.Add(r); if (Rtt.Count > Window) Rtt.RemoveAt(0);
                        Done++; LastRtt = r;
                        if (r < 0) { Lost++; run++; if (run == 2) { Bursts++; BurstEvents++; } } else run = 0;
                    }
                    if (log != null)
                        try { log.WriteLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "," + Host + "," + (r < 0 ? "lost" : r.ToString(CultureInfo.InvariantCulture))); } catch { }
                    long wait = (long)(i + 1) * IntervalMs - w.ElapsedMilliseconds;
                    if (wait > 0) Thread.Sleep((int)wait);
                }
            }
            if (log != null) try { log.Dispose(); } catch { }
            Running = false;
            done();
        });
        th.IsBackground = true;
        th.Start();
    }
}

// ---------- Game mode: real measurements and real fixes ----------
// One connection test: 20 real pings a second to a server, and to your router at the same moments.
class NetResult
{
    public double[] Rtt, Router;          // ms, -1 = lost
    public double Ping, Jitter, LatePct, LostPct, Wobble, RouterPing;
    public double[] Blocks;               // wobble of each 3-second stretch: shows how much the result moves around by itself
    public int Late, LateHome; public bool RouterOk;

    // Late = lost, or more than 10 ms slower than usual: the packets that make a game stutter
    public static NetResult From(double[] rtt, double[] router, int perBlock)
    {
        NetResult r = new NetResult { Rtt = rtt, Router = router };
        List<double> ok = new List<double>(); foreach (double x in rtt) if (x >= 0) ok.Add(x);
        if (ok.Count == 0) { r.LostPct = r.LatePct = 100; r.Blocks = new double[0]; return r; }
        ok.Sort();
        r.Ping = ok[ok.Count / 2]; double low = ok[ok.Count / 10];
        double sum = 0, prev = -1; int nj = 0, lost = 0;
        foreach (double x in rtt)
        {
            if (x < 0) { lost++; prev = -1; continue; }
            if (prev >= 0) { sum += Math.Abs(x - prev); nj++; }
            prev = x;
        }
        r.Jitter = nj > 0 ? sum / nj : 0; r.LostPct = 100.0 * lost / rtt.Length;
        List<double> rk = new List<double>(); if (router != null) foreach (double x in router) if (x >= 0) rk.Add(x);
        r.RouterOk = router != null && rk.Count >= router.Length / 2;
        if (r.RouterOk) { rk.Sort(); r.RouterPing = rk[rk.Count / 2]; }
        List<double> bl = new List<double>(); double bs = 0, all = 0; int bn = 0;
        for (int i = 0; i < rtt.Length; i++)
        {
            bool late = rtt[i] < 0 || rtt[i] > r.Ping + 10;
            if (late) { r.Late++; if (r.RouterOk && (router[i] < 0 || router[i] > r.RouterPing + 8)) r.LateHome++; }
            double w = rtt[i] < 0 ? 100 : Math.Max(0, Math.Min(100, rtt[i] - low));
            bs += w; all += w; bn++;
            if (bn == perBlock) { bl.Add(bs / bn); bs = 0; bn = 0; }
        }
        r.LatePct = 100.0 * r.Late / rtt.Length; r.Wobble = all / rtt.Length; r.Blocks = bl.ToArray();
        return r;
    }
    public bool Dead { get { return LostPct >= 100; } }
    public bool Clean { get { return LostPct <= 0 && LatePct < 1 && Jitter < 3; } }

    static double Se2(double[] b)
    {
        if (b.Length < 2) return 1e9;
        double m = 0, v = 0; foreach (double x in b) m += x; m /= b.Length; foreach (double x in b) v += (x - m) * (x - m);
        return v / (b.Length - 1) / b.Length;
    }
    // 1 = really better, -1 = really worse, 0 = no difference bigger than the normal ups and downs
    public static int Compare(NetResult a, NetResult b)
    {
        double d = a.Wobble - b.Wobble, need = Math.Max(1, 2.5 * Math.Sqrt(Se2(a.Blocks) + Se2(b.Blocks)));
        if (d > need) return 1; if (d < -need) return -1;
        if (a.Ping - b.Ping >= 3) return 1; if (b.Ping - a.Ping >= 3) return -1;
        return 0;
    }

    // the fair test: short turns with the setting off and on. 1 = on is better, -1 = on is worse, 0 = no clear difference
    public static int CompareTurns(List<NetResult> off, List<NetResult> on)
    {
        double[] a = new double[off.Count], b = new double[on.Count]; double ma = 0, mb = 0;
        for (int i = 0; i < a.Length; i++) { a[i] = off[i].Wobble; ma += a[i] / a.Length; }
        for (int i = 0; i < b.Length; i++) { b[i] = on[i].Wobble; mb += b[i] / b.Length; }
        double d = ma - mb, need = Math.Max(1, 3 * Math.Sqrt(Se2(a) + Se2(b)));
        return d > need ? 1 : d < -need ? -1 : 0;
    }
    public static double AvgLate(List<NetResult> l) { double s = 0; foreach (NetResult r in l) s += r.LatePct; return l.Count > 0 ? s / l.Count : 0; }

    // what the spikes point to, in plain words
    public string Cause()
    {
        if (Late < 3) return "";
        if (!RouterOk) return "Your router doesn't answer pings, so I can't tell if the spikes start at home or further out.";
        string n = LateHome + " of " + Late + " late packets were late at your router too. ";
        return LateHome * 2 >= Late
            ? n + "So it starts at home, on the Wi-Fi between this PC and the router or on a busy router, before your internet provider."
            : n + "So most of it starts past your router: your internet provider, or something filling up your internet.";
    }

    public static NetResult Measure(IPAddress host, IPAddress router, int seconds, Action<int> secondsLeft, Func<bool> cancel, Func<bool> finish = null, double[] sentAt = null)
    {
        int n = seconds * 20; double[] a = new double[n], b = router != null ? new double[n] : null;
        for (int i = 0; i < n; i++) { a[i] = -1; if (b != null) b[i] = -1; }
        int mt, mc; ThreadPool.GetMinThreads(out mt, out mc); if (mt < 100) ThreadPool.SetMinThreads(100, mc); // unanswered pings must never hold up the others
        int open = 0; Stopwatch w = Stopwatch.StartNew(); bool routerOn = b != null; object lk = new object(); bool closed = false;
        Action<IPAddress, double[], int> send = (ip, into, i) =>
        {
            Ping p = new Ping(); Interlocked.Increment(ref open);
            p.PingCompleted += (s, e) =>
            {
                lock (lk) if (!closed && e.Error == null && !e.Cancelled && e.Reply != null && e.Reply.Status == IPStatus.Success) into[i] = e.Reply.RoundtripTime;
                Interlocked.Decrement(ref open); try { p.Dispose(); } catch { }
            };
            try { p.SendAsync(ip, 1000, new byte[32], null); } catch { Interlocked.Decrement(ref open); }
        };
        for (int i = 0; i < n; i++)
        {
            if (cancel()) return null;
            if (finish != null && finish()) { n = i; break; } // enough seen: keep what we have
            if (sentAt != null) sentAt[i] = w.Elapsed.TotalSeconds;
            if (routerOn && i == 40) lock (lk) { routerOn = false; for (int k = 0; k < 20; k++) if (b[k] >= 0) routerOn = true; } // some routers ignore pings: stop asking
            send(host, a, i); if (routerOn) send(router, b, i);
            if (i % 20 == 0) secondsLeft(seconds - i / 20);
            long wait = (i + 1) * 50L - w.ElapsedMilliseconds; if (wait > 0) Thread.Sleep((int)wait);
        }
        for (int i = 0; i < 24 && Volatile.Read(ref open) > 0; i++) Thread.Sleep(50);
        lock (lk) closed = true;
        if (n < a.Length) { Array.Resize(ref a, n); if (b != null) Array.Resize(ref b, n); }
        return From(a, b, 60);
    }
}

// Lag under load (bufferbloat): how much your ping grows while your internet is full.
// The app only watches: a speed test in the browser makes the traffic, and the network adapter's own counters say when.
class LoadLag
{
    public struct Load { public double T, Down, Up; }   // seconds since the start, Mbps
    public double[] Ping = new double[3], Worst = new double[3], Lost = new double[3], Mbps = new double[3], Router = new double[3]; // 0 idle, 1 downloading, 2 uploading
    public int[] N = new int[3]; public bool BusyAtStart;
    public const double IdleSec = 6;

    public static LoadLag From(double[] rtt, double[] router, double[] at, List<Load> loads)
    {
        LoadLag r = new LoadLag(); double pd = 0, pu = 0, id = 0; int ni = 0;
        foreach (Load l in loads)
        {
            if (l.T < IdleSec) { id += l.Down + l.Up; ni++; continue; }
            if (l.Down > l.Up) pd = Math.Max(pd, l.Down); else pu = Math.Max(pu, l.Up); // small replies during a download aren't an upload
        }
        r.BusyAtStart = ni > 0 && id / ni > 3;
        List<double>[] ok = new List<double>[3], ro = new List<double>[3]; int[] lost = new int[3];
        for (int k = 0; k < 3; k++) { ok[k] = new List<double>(); ro[k] = new List<double>(); }
        int j = 0;
        for (int i = 0; i < rtt.Length; i++)
        {
            int k = -1;
            if (at[i] < IdleSec) k = 0;
            else
            {
                while (j < loads.Count - 1 && loads[j].T < at[i]) j++;
                if (loads.Count > 0) k = Phase(loads[j], Math.Max(5, pd * 0.5), Math.Max(1, pu * 0.5));
                if (k == 0) k = -1; // between the two halves of a speed test: neither idle nor loaded
            }
            if (k < 0) continue;
            r.N[k]++; if (rtt[i] < 0) lost[k]++; else ok[k].Add(rtt[i]);
            if (router != null && router[i] >= 0) ro[k].Add(router[i]);
        }
        for (int k = 0; k < 3; k++)
        {
            if (r.N[k] > 0) r.Lost[k] = 100.0 * lost[k] / r.N[k];
            r.Ping[k] = Pick(ok[k], 0.5); r.Worst[k] = Pick(ok[k], 0.95); r.Router[k] = ro[k].Count * 2 >= r.N[k] ? Pick(ro[k], 0.5) : -1;
        }
        r.Mbps[1] = Typical(loads, 1, pd, pu); r.Mbps[2] = Typical(loads, 2, pd, pu);
        return r;
    }
    public static int Phase(Load l, double needDown, double needUp) { return l.Down > l.Up ? (l.Down >= needDown ? 1 : 0) : l.Up >= needUp ? 2 : 0; }
    static double Typical(List<Load> loads, int phase, double pd, double pu)
    {
        List<double> v = new List<double>(); foreach (Load l in loads) if (l.T >= IdleSec && Phase(l, Math.Max(5, pd * 0.5), Math.Max(1, pu * 0.5)) == phase) v.Add(phase == 1 ? l.Down : l.Up);
        return Pick(v, 0.5);
    }
    static double Pick(List<double> v, double q) { if (v.Count == 0) return -1; v.Sort(); return v[(int)Math.Min(v.Count - 1, v.Count * q)]; }

    public bool Has(int k) { return N[k] >= 40 && Ping[k] >= 0; }   // at least 2 seconds of pings
    public double Rise(int k) { return Math.Max(0, Ping[k] - Ping[0]); }
    static string F(double v) { return v.ToString(v < 10 ? "0.#" : "0", CultureInfo.InvariantCulture); }
    public string Verdict()
    {
        if (!Has(0)) return "No replies before the test started, so there's nothing to compare with. Check that you're online and try again.";
        if (!Has(1) && !Has(2)) return "I didn't see a speed test running. Press GO on the website after it opens, and use the same PC and internet.";
        int w = Has(1) && (!Has(2) || Rise(1) >= Rise(2)) ? 1 : 2; double up = Rise(w); string when = w == 1 ? "downloading" : "uploading";
        string t = up < 10 ? "Great: your ping hardly changes when your internet is full (+" + F(up) + " ms). Bufferbloat isn't your problem."
            : up < 30 ? "Fine: +" + F(up) + " ms while " + when + ". You might notice it in a close fight, but it isn't a big problem."
            : up < 60 ? "Noticeable: +" + F(up) + " ms while " + when + ". Games will feel worse when something is using your internet."
            : "Bad: +" + F(up) + " ms while " + when + ". This is bufferbloat, and it can cause real lag and rubber-banding whenever someone is " + when + ".";
        if (up >= 30)
        {
            bool known = Router[0] >= 0 && Router[w] >= 0;
            if (known && Router[w] - Router[0] >= up * 0.5) t += "\r\nIt builds up on your Wi-Fi, before your router. Use a cable or 5 GHz. A router setting like SQM won't fix this part.";
            else
            {
                t += known ? "\r\nIt builds up past your Wi-Fi, where your router meets your provider." : "";
                t += "\r\nThe fix is SQM or Smart Queue in your router's settings.";
                if (Has(1) && Has(2)) t += " Good starting limits for your speeds: " + F(Mbps[1] * 0.9) + " Mbps down and " + F(Mbps[2] * 0.9) + " Mbps up.";
                t += " Without it, pause downloads and uploads while you play.";
            }
        }
        for (int k = 1; k < 3; k++) if (Has(k) && Lost[k] >= 2) t += "\r\n" + F(Lost[k]) + "% of packets were lost while " + (k == 1 ? "downloading" : "uploading") + ".";
        if (!Has(1)) t += "\r\nNo download was seen, so this only covers uploading."; if (!Has(2)) t += "\r\nNo upload was seen, so this only covers downloading. Let the speed test finish next time.";
        if (BusyAtStart) t += "\r\nSomething was already using your internet before the test, so the real rise may be bigger.";
        return t;
    }
}

// Wi-Fi steady mode: asks the Wi-Fi driver to stop scanning for other networks and saving power while you play.
// This is Windows' own "media streaming" setting. It's temporary, and turned back to what it was afterwards.
class WifiSteady
{
    [DllImport("wlanapi.dll")] static extern int WlanOpenHandle(int ver, IntPtr res, out int neg, out IntPtr h);
    [DllImport("wlanapi.dll")] static extern int WlanCloseHandle(IntPtr h, IntPtr res);
    [DllImport("wlanapi.dll")] static extern int WlanEnumInterfaces(IntPtr h, IntPtr res, out IntPtr list);
    [DllImport("wlanapi.dll")] static extern int WlanQueryInterface(IntPtr h, ref Guid g, int op, IntPtr res, out int size, out IntPtr data, IntPtr type);
    [DllImport("wlanapi.dll")] static extern int WlanSetInterface(IntPtr h, ref Guid g, int op, int size, ref int data, IntPtr res);
    [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr p);
    const int ScanOp = 2, StreamOp = 3;
    class Old { public Guid G; public int Scan, Stream; }
    IntPtr h = IntPtr.Zero; readonly List<Old> old = new List<Old>();

    static List<Guid> Connected(IntPtr h)
    {
        List<Guid> o = new List<Guid>(); IntPtr list;
        if (WlanEnumInterfaces(h, IntPtr.Zero, out list) != 0) return o;
        try
        {
            int n = Marshal.ReadInt32(list);
            for (int i = 0; i < n; i++)
            {
                int at = 8 + i * 532; byte[] g = new byte[16]; // GUID, 256-character name, state (1 = connected)
                for (int k = 0; k < 16; k++) g[k] = Marshal.ReadByte(list, at + k);
                if (Marshal.ReadInt32(list, at + 528) == 1) o.Add(new Guid(g));
            }
        }
        finally { WlanFreeMemory(list); }
        return o;
    }
    int Get(Guid g, int op)
    {
        int size; IntPtr d; if (WlanQueryInterface(h, ref g, op, IntPtr.Zero, out size, out d, IntPtr.Zero) != 0) return -1;
        int v = size >= 4 ? Marshal.ReadInt32(d) : -1; WlanFreeMemory(d); return v < 0 ? -1 : v != 0 ? 1 : 0;
    }
    bool Set(Guid g, int op, int v) { return WlanSetInterface(h, ref g, op, 4, ref v, IntPtr.Zero) == 0; }

    public bool On { get { return old.Count > 0; } }
    public string TurnOn()
    {
        if (On) return "On";
        try
        {
            int neg; if (WlanOpenHandle(2, IntPtr.Zero, out neg, out h) != 0) { h = IntPtr.Zero; return "No Wi-Fi on this PC, so there's nothing to change"; }
            List<Guid> gs = Connected(h);
            if (gs.Count == 0) { Close(); return "Not on Wi-Fi, so there's nothing to change. A cable is the best setup"; }
            int okN = 0;
            foreach (Guid g in gs)
            {
                Old o = new Old { G = g, Scan = Get(g, ScanOp), Stream = Get(g, StreamOp) };
                bool a = Set(g, StreamOp, 1), b = Set(g, ScanOp, 0);
                if (a || b) old.Add(o);
                if ((a && Get(g, StreamOp) == 1) || (b && Get(g, ScanOp) == 0)) okN++; // ask Windows again: did it really change?
            }
            if (old.Count == 0) { Close(); return "Your Wi-Fi driver doesn't support this"; }
            return okN > 0 ? "On: scanning and power saving stopped (checked with Windows)" : "Asked for, but Windows didn't confirm the change";
        }
        catch (DllNotFoundException) { return "No Wi-Fi on this PC, so there's nothing to change"; }
        catch (Exception ex) { return "Couldn't change it: " + ex.Message; }
    }
    // for the fair test: switch it off and on again without forgetting the original settings
    public void Flip(bool on) { foreach (Old o in old) { Set(o.G, StreamOp, on ? 1 : o.Stream == 1 ? 1 : 0); Set(o.G, ScanOp, on ? 0 : o.Scan == 0 ? 0 : 1); } }

    // the Wi-Fi channel in use, or 0 if not on Wi-Fi. Needs no special permission (signal strength would ask for your location)
    public static int Channel()
    {
        WifiSteady w = new WifiSteady();
        try
        {
            int neg; if (WlanOpenHandle(2, IntPtr.Zero, out neg, out w.h) != 0) { w.h = IntPtr.Zero; return 0; }
            foreach (Guid g0 in Connected(w.h))
            {
                Guid g = g0; int size; IntPtr d; if (WlanQueryInterface(w.h, ref g, 8, IntPtr.Zero, out size, out d, IntPtr.Zero) != 0) return -1;
                int v = size >= 4 ? Marshal.ReadInt32(d) : -1; WlanFreeMemory(d); return v;
            }
        }
        catch { }
        finally { w.Close(); }
        return 0;
    }
    // what that means for gaming. mbps = the link speed between this PC and the router
    public static string Advice(int channel, double mbps)
    {
        if (channel == 0) return "";
        string sp = mbps > 0 ? ", link speed " + Math.Round(mbps) + " Mbps" : "";
        if (channel < 0) return "You're on Wi-Fi" + sp + ". A cable to the router is steadier.";
        if (channel <= 14 && mbps <= 600) return "You're on 2.4 GHz Wi-Fi (channel " + channel + sp + "). That's the crowded band, shared with neighbors, Bluetooth and microwaves. Switch to your router's 5 GHz network, or use a cable.";
        if (channel <= 14) return "You're on Wi-Fi channel " + channel + sp + ", which looks like the 6 GHz band: the best one. Only a cable is steadier.";
        return "You're on 5 or 6 GHz Wi-Fi (channel " + channel + sp + "), which is the right choice. " + (mbps > 0 && mbps < 200 ? "The link speed is low, so the signal is probably weak: move closer to the router, or use a cable." : "If spikes keep coming, move closer to the router or use a cable.");
    }
    public void TurnOff()
    {
        try { foreach (Old o in old) { Set(o.G, StreamOp, o.Stream == 1 ? 1 : 0); Set(o.G, ScanOp, o.Scan == 0 ? 0 : 1); } } catch { }
        old.Clear(); Close();
    }
    void Close() { try { if (h != IntPtr.Zero) WlanCloseHandle(h, IntPtr.Zero); } catch { } h = IntPtr.Zero; }
    // after a crash: put Wi-Fi back to the Windows defaults
    public static void Repair()
    {
        WifiSteady w = new WifiSteady();
        try
        {
            int neg; if (WlanOpenHandle(2, IntPtr.Zero, out neg, out w.h) != 0) { w.h = IntPtr.Zero; return; }
            foreach (Guid g in Connected(w.h)) { w.Set(g, StreamOp, 0); w.Set(g, ScanOp, 1); }
        }
        catch { }
        finally { w.Close(); }
    }
}

// Pauses the two Windows services that download updates and Store apps. Nothing is disabled: a small helper with admin permission
// keeps them stopped while Game mode is on, and starts them again when it's turned off, the app closes or crashes, or after 6 hours.
static class DownloadPause
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenSCManager(string m, string db, int access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenService(IntPtr scm, string name, int access);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool QueryServiceStatus(IntPtr s, int[] status);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool ControlService(IntPtr s, int code, int[] status);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool StartService(IntPtr s, int n, IntPtr args);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr s);
    public static readonly string[] Names = { "DoSvc", "BITS" }; // Delivery Optimization, Background Intelligent Transfer

    // op: 0 = just look, 1 = stop, 2 = start. Gives back the state: 1 stopped, 4 running, 0 unknown
    static int Svc(string name, int op)
    {
        IntPtr m = OpenSCManager(null, null, 1); if (m == IntPtr.Zero) return 0;
        IntPtr s = OpenService(m, name, 4 | (op == 1 ? 0x20 : 0) | (op == 2 ? 0x10 : 0));
        try
        {
            if (s == IntPtr.Zero) return 0;
            int[] st = new int[7];
            if (op == 1) ControlService(s, 1, st);
            if (op == 2) StartService(s, 0, IntPtr.Zero);
            return QueryServiceStatus(s, st) ? st[1] : 0;
        }
        finally { if (s != IntPtr.Zero) CloseServiceHandle(s); CloseServiceHandle(m); }
    }
    public static bool AllStopped() { try { foreach (string n in Names) if (Svc(n, 0) != 1) return false; return true; } catch { return false; } }

    static EventWaitHandle off; static Process helper;
    public static bool HelperAlive { get { try { return helper != null && !helper.HasExited; } catch { return false; } } }
    static string EventName(int pid) { return @"Local\DesyncKillerGameMode_" + pid.ToString(CultureInfo.InvariantCulture); }

    public static string TurnOn()
    {
        if (HelperAlive) return null;
        int pid = Process.GetCurrentProcess().Id; bool made;
        EventWaitHandleSecurity sec = new EventWaitHandleSecurity();
        sec.AddAccessRule(new EventWaitHandleAccessRule(WindowsIdentity.GetCurrent().User, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), EventWaitHandleRights.Synchronize, AccessControlType.Allow));
        off = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(pid), out made, sec); off.Reset();
        try { helper = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--gm-helper=" + pid.ToString(CultureInfo.InvariantCulture)) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden }); }
        catch (System.ComponentModel.Win32Exception ex) { Drop(); return ex.NativeErrorCode == 1223 ? "Not paused: you declined the admin request" : "Couldn't pause: " + ex.Message; }
        return null;
    }
    static void Drop() { if (off != null) { off.Close(); off = null; } }
    public static void TurnOff() { try { if (off != null) off.Set(); } catch { } Drop(); helper = null; }

    // the helper: the same app started with admin permission, with no window
    public static void RunHelper(string arg)
    {
        int pid; if (!int.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out pid)) return;
        List<string> stopped = new List<string>();
        try
        {
            using (Process app = Process.GetProcessById(pid))
            using (EventWaitHandle ev = EventWaitHandle.OpenExisting(EventName(pid), EventWaitHandleRights.Synchronize))
            {
                Stopwatch w = Stopwatch.StartNew();
                do
                {
                    foreach (string n in Names) if (Svc(n, 0) == 4) { Svc(n, 1); if (!stopped.Contains(n)) stopped.Add(n); }
                } while (!ev.WaitOne(3000) && !app.HasExited && w.Elapsed.TotalHours < 6);
            }
        }
        catch { }
        finally
        {
            foreach (string n in stopped)
                for (int i = 0; i < 20; i++) { try { if (Svc(n, 2) == 4) break; } catch { } Thread.Sleep(500); }
        }
    }
}

// Which of your apps have open internet connections
class NetApp { public string Key, Name, Note; public int Conns; public bool Game; public List<int> Pids = new List<int>(); }
static class NetApps
{
    [DllImport("iphlpapi.dll")] static extern int GetExtendedTcpTable(IntPtr t, ref int size, bool order, int family, int cls, int res);
    static readonly string[] Hide = { "explorer", "svchost", "system", "idle", "dwm", "csrss", "winlogon", "sihost", "taskhostw", "runtimebroker", "searchhost", "searchapp", "startmenuexperiencehost",
        "shellexperiencehost", "textinputhost", "systemsettings", "securityhealthsystray", "ctfmon", "backgroundtaskhost", "applicationframehost", "lockapp", "smartscreen", "widgets", "widgetservice" };
    static readonly string[] Games = { "robloxplayer", "roblox", "fortnite", "easyanticheat", "beservice", "beclient", "vgc", "vgtray", "valorant", "cs2", "pioneer", "arcraiders", "tslgame" };
    static readonly string[,] Notes = {
        { "steam", "Downloads game updates. Keep it open if your game started from it" }, { "epicgameslauncher", "Downloads game updates. Keep it open if your game started from it" }, { "battle.net", "Downloads game updates. Keep it open if your game started from it" },
        { "onedrive", "Syncs files, which can fill your upload" }, { "dropbox", "Syncs files, which can fill your upload" }, { "googledrivefs", "Syncs files, which can fill your upload" },
        { "qbittorrent", "Downloads and uploads: close this one first" }, { "utorrent", "Downloads and uploads: close this one first" }, { "bittorrent", "Downloads and uploads: close this one first" },
        { "obs64", "Uses a lot of upload if you're streaming" }, { "chrome", "Videos and downloads use the most" }, { "msedge", "Videos and downloads use the most" }, { "firefox", "Videos and downloads use the most" }, { "opera", "Videos and downloads use the most" }, { "brave", "Videos and downloads use the most" },
        { "discord", "Voice uses very little. Screen sharing uses a lot" }, { "spotify", "Uses very little" } };

    static bool Loopback(IntPtr t, int at, bool v6)
    {
        if (!v6) { byte b = Marshal.ReadByte(t, at); return b == 127 || b == 0; }
        bool zero = true; for (int i = 0; i < 10; i++) if (Marshal.ReadByte(t, at + i) != 0) zero = false;
        if (!zero) return false;
        if (Marshal.ReadByte(t, at + 10) == 255) return Marshal.ReadByte(t, at + 12) == 127; // an IPv4 address written as IPv6
        for (int i = 10; i < 15; i++) if (Marshal.ReadByte(t, at + i) != 0) return false;
        return Marshal.ReadByte(t, at + 15) <= 1; // ::1 and ::
    }
    public static Dictionary<int, int> Connections() // process id -> open connections to other machines
    {
        Dictionary<int, int> o = new Dictionary<int, int>();
        for (int f = 0; f < 2; f++)
        {
            bool v6 = f == 1; int row = v6 ? 56 : 24, size = 0, rc = 122; IntPtr t = IntPtr.Zero;
            try
            {
                for (int tries = 0; tries < 5 && rc == 122; tries++) // the list can grow between asking its size and reading it
                {
                    if (t != IntPtr.Zero) { Marshal.FreeHGlobal(t); t = IntPtr.Zero; }
                    if (size > 0) { size += 1024; t = Marshal.AllocHGlobal(size); }
                    rc = GetExtendedTcpTable(t, ref size, false, v6 ? 23 : 2, 5, 0);
                }
                if (rc != 0 || t == IntPtr.Zero) continue;
                int n = Marshal.ReadInt32(t);
                for (int i = 0; i < n; i++)
                {
                    int at = 4 + i * row;
                    if (Marshal.ReadInt32(t, at + (v6 ? 48 : 0)) != 5 || Loopback(t, at + (v6 ? 24 : 12), v6)) continue; // 5 = connected
                    int pid = Marshal.ReadInt32(t, at + (v6 ? 52 : 20)), c; o.TryGetValue(pid, out c); o[pid] = c + 1;
                }
            }
            finally { if (t != IntPtr.Zero) Marshal.FreeHGlobal(t); }
        }
        return o;
    }
    public static List<NetApp> List() { return Group(Connections()); }
    public static List<NetApp> Group(Dictionary<int, int> conns)
    {
        Dictionary<string, NetApp> by = new Dictionary<string, NetApp>(); Process me = Process.GetCurrentProcess();
        foreach (KeyValuePair<int, int> kv in conns)
        {
            try
            {
                using (Process p = Process.GetProcessById(kv.Key))
                {
                    if (p.Id == me.Id || p.SessionId != me.SessionId) continue; // only apps you started, never Windows services
                    string key = p.ProcessName.ToLowerInvariant(); if (Array.IndexOf(Hide, key) >= 0) continue;
                    NetApp a;
                    if (!by.TryGetValue(key, out a))
                    {
                        string nm = p.ProcessName; try { string d = p.MainModule.FileVersionInfo.FileDescription; if (!string.IsNullOrEmpty(d) && d.Trim().Length > 1) nm = d.Trim(); } catch { }
                        if (nm.Length > 34) nm = nm.Substring(0, 33) + "\u2026";
                        by[key] = a = new NetApp { Key = key, Name = nm, Note = "" };
                        foreach (string g in Games) if (key.StartsWith(g)) a.Game = true;
                        for (int i = 0; i < Notes.GetLength(0); i++) if (key.StartsWith(Notes[i, 0])) a.Note = Notes[i, 1];
                        if (a.Game) a.Note = "Your game or its anti-cheat: leave it open";
                    }
                    a.Conns += kv.Value; a.Pids.Add(p.Id);
                }
            }
            catch { } // it closed in the meantime, or Windows won't let us look at it
        }
        List<NetApp> o = new List<NetApp>(by.Values);
        o.Sort((x, y) => { int d = (y.Note != "" && !y.Game ? 1 : 0) - (x.Note != "" && !x.Game ? 1 : 0); return d != 0 ? d : y.Conns.CompareTo(x.Conns); });
        return o;
    }
    public static List<Process> Procs(string key)
    {
        List<Process> o = new List<Process>(); int ses = Process.GetCurrentProcess().SessionId;
        foreach (Process p in Process.GetProcesses()) { bool keep = false; try { keep = p.ProcessName.ToLowerInvariant() == key && p.SessionId == ses; } catch { } if (keep) o.Add(p); else p.Dispose(); }
        return o;
    }
}

class DBPanel : Panel
{
    public DBPanel() { DoubleBuffered = true; ResizeRedraw = true; }
}

class MainForm : Form
{
    // dark theme
    static readonly Color BG = Color.FromArgb(14, 14, 14), Ink = Color.FromArgb(242, 242, 242), RedC = Color.FromArgb(255, 46, 84),
        Grey = Color.FromArgb(150, 150, 150), LineC = Color.FromArgb(44, 44, 44), Field = Color.FromArgb(32, 32, 32);

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { int on = 1; if (DwmSetWindowAttribute(Handle, 20, ref on, 4) != 0) DwmSetWindowAttribute(Handle, 19, ref on, 4); } catch { }
    }

    static readonly string[] SKey = { "lat", "jit", "loss", "rate", "off", "drift" };
    static readonly string[] SName = { "Latency", "Jitter", "Packet loss", "Send rate", "Clock offset", "Clock drift" };
    static readonly string[] SUnit = { "ms", "ms", "%", "Hz", "ms", "ms/s" };
    static readonly int[] SMin = { 0, 0, 0, 2, -2000, 0 };
    static readonly int[] SMax = { 250, 500, 30, 120000, 2000, 50 };
    static readonly int[] SScale = { 1, 1, 2, 1, 1, 2 }; // trackbar steps per unit

    static readonly string[] FKey = { "sync", "stale", "pred", "red", "smooth" };
    static readonly string[] FName = { "Clock sync", "Drop stale packets", "Prediction", "Redundancy", "Smooth corrections" };
    static readonly string[] FDesc = {
        "NTP-style pings estimate the host clock, so the age of each update is known",
        "Sequence numbers ignore late, out-of-order updates",
        "Projects the last update forward to now. Pick the method below",
        "Each packet repeats the last 2 snapshots, so one loss costs nothing",
        "Blends corrections over ~100 ms (~8 ms with V5 and Adaptive) so the marker never jumps" };

    static readonly string[] PName = { "LAN", "Home Wi-Fi", "4G mobile", "Bad Wi-Fi", "Satellite" };
    static readonly double[,] PVal = { { 2, 1, 0 }, { 25, 10, 1 }, { 70, 30, 2 }, { 120, 70, 8 }, { 250, 40, 3 } };

    readonly Sim sim = new Sim();
    float S = 1f;
    DBPanel track, chart;
    Label nAvg, nP95, fAvg, fP95, gain, jumps, headline, status;
    readonly Dictionary<string, TrackBar> bars = new Dictionary<string, TrackBar>();
    readonly Dictionary<string, TextBox> vals = new Dictionary<string, TextBox>(); // typeable value boxes next to the sliders
    readonly Dictionary<string, CheckBox> checks = new Dictionary<string, CheckBox>();
    Button pauseBtn, pingBtn; TextBox hostBox;
    bool paused, loading;
    readonly Stopwatch sw = Stopwatch.StartNew();
    double lastMs, acc; int statTick;
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly string settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DesyncKiller", "settings.txt");
    readonly string oldSettingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DesyncMinimizer", "settings.txt");

    int Px(float v) { return (int)Math.Round(v * S); }

    // ---------- modes ----------
    int mode;
    MvS mvs;
    readonly RBCheck rb = new RBCheck();
    Control view0, view1, view2, view3, viewSet, viewWave, viewDns, viewGame;
    TrackBar momBar, bounceBar;
    Label jumboInfo, compareInfo; Button compareBtn;
    ComboBox moveCombo; bool refreshingMoves; const string SavedPrefix = "Saved wave: ";
    Label predInfo, driftNow;
    bool overclock; // unlocks send rates above 8000 Hz, up to 120,000 Hz
    Control[] views;
    // background / startup / saving
    NotifyIcon tray; ContextMenuStrip trayMenu; ToolStripMenuItem trayRbItem;
    bool allowShow = true, reallyExit, trayHintShown;
    bool setStartHidden = true, setBgMonitor = true, setCloseToTray = true, setNotify = true, setLog = true;
    string LoadedRbHost; int loadedRbDur = 1;
    int trayTick, lastBurstSeen; DateTime lastAlert = DateTime.MinValue;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static string DataDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Desync Killer"); } }
    TableLayoutPanel rootT;
    const string AppVersion = "6.2";
    static readonly string[,] Links = {
        { "X  (Twitter)", "@sokeethh", "https://x.com/sokeethh" },
        { "YouTube", "@saatuoi", "https://www.youtube.com/@saatuoi" },
        { "GitHub (source code)", "saatuoi/desync-killer", "https://github.com/saatuoi/desync-killer" } };
    FlowLayoutPanel gNet, gFix0, gActs, gTest0, gFix1, gRB;
    Button[] modeBtns;
    DBPanel arena, rbGraph;
    Label mvHead, mvPulls, mvBig, mvGap, mvDrop, rbHead, rbStats, rbVerdict;
    Button rbBtn; TextBox rbHost; ComboBox rbDur;
    readonly Dictionary<string, CheckBox> checks1 = new Dictionary<string, CheckBox>();

    static readonly string[] MKey = { "rec", "inred", "msmooth", "auto" };
    static readonly string[] MName = { "Reconciliation", "Repeat recent inputs", "Smooth corrections", "Auto-dodge bot" };
    static readonly string[] MDesc = {
        "When the server's answer arrives, replay your moves it hasn't seen yet instead of snapping back",
        "Every packet repeats your recent inputs, so a lost packet doesn't lose your dodge. More copies survive longer loss bursts",
        "Blends small corrections over ~120 ms instead of teleporting you",
        "Moves and dodges for you. Use WASD or the arrow keys + Space to play yourself" };

    public MainForm()
    {
        using (Graphics g = CreateGraphics()) S = g.DpiX / 96f;
        mvs = new MvS(sim);
        if (Program.CpuWarnTest >= 0) CpuWarnPct = Program.CpuWarnTest;
        Text = "Desync Killer";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        BackColor = BG; ForeColor = Ink;
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(Px(1200), Px(800));
        MinimumSize = new Size(Px(860), Px(620));
        StartPosition = FormStartPosition.CenterScreen;

        LoadSettings();
        allowShow = !(Program.Background && setStartHidden);
        if (IsStartupOn()) SetStartup(true); // keep the startup entry pointing at this copy of the app

        TableLayoutPanel root = rootT = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(Px(16), 0, Px(8), Px(10)) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(440)));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        Panel host = new Panel { Dock = DockStyle.Fill };
        view0 = BuildView0(); view1 = BuildView1(); view2 = BuildView2(); view3 = BuildView3(); viewSet = BuildViewSettings(); viewWave = BuildViewWave(); viewDns = BuildViewDns(); viewGame = BuildViewGame();
        views = new Control[] { view0, view1, view2, viewSet, view3, viewWave, viewDns, viewGame };
        foreach (Control c in views) host.Controls.Add(c);
        root.Controls.Add(host, 0, 0);

        FlowLayoutPanel side = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(Px(12), Px(4), 0, 0) };
        side.HandleCreated += (s, e) => { try { SetWindowTheme(side.Handle, "DarkMode_Explorer", null); } catch { } };
        root.Controls.Add(side, 1, 0);
        BuildSide(side);
        RefreshWaveList(); // now that the Movement list exists, add the saved waves to it

        Panel header = new Panel { Dock = DockStyle.Top, Height = Px(134), Padding = new Padding(Px(16), Px(10), Px(16), 0) };
        header.Paint += (s, e) => { using (SolidBrush b = new SolidBrush(RedC)) e.Graphics.FillRectangle(b, 0, 0, header.Width, Px(4)); };
        Label title = new Label { Text = "Desync Killer", Font = new Font("Segoe UI", 24f, FontStyle.Bold), AutoSize = true, Location = new Point(Px(14), Px(12)) };
        string[] tn = { "Desync sim", "Me vs Server", "Rubber-band check", "Settings", "About", "Wave creator", "DNS changer", "Game mode" };
        int[][] order = { new[] { GM, 2, 6, 3, 4 }, new[] { 0, 1, 5 } }; // two rows: what's real, and what's only a simulation
        modeBtns = new Button[8];
        header.Controls.Add(title);
        for (int r = 0; r < 2; r++)
        {
            FlowLayoutPanel tabs = new FlowLayoutPanel { Size = new Size(Px(10), Px(34)), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Location = new Point(Px(18), Px(56 + r * 40)), WrapContents = false };
            tabs.Controls.Add(new Label { Text = r == 0 ? "Real" : "Simulation only", ForeColor = Grey, AutoSize = false, Width = Px(108), Height = Px(30), TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0) });
            foreach (int i in order[r])
            {
                int idx = i;
                Button b = Btn(tn[i]);
                b.FlatAppearance.BorderSize = 1;
                b.MinimumSize = new Size(0, Px(30));
                b.Click += (s, e) => SetMode(idx);
                modeBtns[i] = b; tabs.Controls.Add(b);
            }
            header.Controls.Add(tabs);
        }

        Controls.Add(root);
        Controls.Add(header);

        SyncUI();
        SetMode(Math.Max(0, Math.Min(7, Program.StartMode)));
        timer.Interval = 15;
        timer.Tick += Tick;
        timer.Start();
        CreateTray();
        if (gmRepair) { gmRepair = false; WifiSteady.Repair(); SaveSettings(); } // it closed unexpectedly last time: put Wi-Fi back
        simThread = new Thread(SimLoop) { IsBackground = true, Name = "Desync Killer simulation" };
        simThread.Start();
        if (Program.Background && setBgMonitor) StartRB(rbHost.Text.Trim(), 4);
    }

    Control BuildView0()
    {
        TableLayoutPanel v = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        v.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        v.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
        v.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
        v.Controls.Add(new Label { Text = "Simulation only: this doesn't change your games or ping.  Grey = host.  Red = naive.  White = fixed.", ForeColor = Grey, AutoSize = true }, 0, 0);
        track = new DBPanel { Dock = DockStyle.Fill, BackColor = BG };
        track.Paint += PaintTrack;
        v.Controls.Add(track, 0, 1);

        Panel bottom = new Panel { Dock = DockStyle.Fill };
        chart = new DBPanel { Dock = DockStyle.Fill, BackColor = BG };
        chart.Paint += PaintChart;
        TableLayoutPanel statsRow = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, RowCount = 1, AutoSize = true };
        for (int i = 0; i < 3; i++) statsRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        statsRow.Controls.Add(MakeStat("Naive client, avg desync", RedC, out nAvg, out nP95), 0, 0);
        statsRow.Controls.Add(MakeStat("Fixed client, avg desync", Ink, out fAvg, out fP95), 1, 0);
        statsRow.Controls.Add(MakeStat("Desync removed", Ink, out gain, out jumps), 2, 0);
        headline = new Label { Dock = DockStyle.Top, AutoSize = false, Height = Px(40), Text = "Measuring desync...", Font = new Font("Segoe UI", 15f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
        bottom.Controls.Add(chart); bottom.Controls.Add(statsRow); bottom.Controls.Add(headline);
        v.Controls.Add(bottom, 0, 2);
        return v;
    }

    Control BuildView1()
    {
        Panel v = new Panel { Dock = DockStyle.Fill };
        arena = new DBPanel { Dock = DockStyle.Fill, BackColor = BG };
        arena.Paint += PaintArena;
        TableLayoutPanel statsRow = new TableLayoutPanel { Dock = DockStyle.Bottom, ColumnCount = 3, RowCount = 1, AutoSize = true };
        for (int i = 0; i < 3; i++) statsRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.3f));
        Label d1, d2;
        statsRow.Controls.Add(MakeStat("Pull-backs per minute", RedC, out mvPulls, out d1), 0, 0);
        statsRow.Controls.Add(MakeStat("Biggest pull-back", Ink, out mvBig, out d2), 1, 0);
        statsRow.Controls.Add(MakeStat("You vs server, avg gap", Ink, out mvGap, out mvDrop), 2, 0);
        d1.Text = "jumps bigger than 75 ms"; d2.Text = "in the last minute";
        mvHead = new Label { Dock = DockStyle.Top, AutoSize = false, Height = Px(64), Font = new Font("Segoe UI", 13f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft,
            Text = "Red = what you see.  Pink = where the server has you.  Simulation only: it doesn't change your games." };
        v.Controls.Add(arena); v.Controls.Add(statsRow); v.Controls.Add(mvHead);
        return v;
    }

    Control BuildView2()
    {
        Panel v = new Panel { Dock = DockStyle.Fill };
        rbGraph = new DBPanel { Dock = DockStyle.Fill, BackColor = BG };
        rbGraph.Paint += PaintRB;
        rbStats = new Label { Dock = DockStyle.Bottom, AutoSize = false, Height = Px(64), ForeColor = Grey, Font = new Font("Segoe UI", 10.5f) };
        rbVerdict = new Label { Dock = DockStyle.Bottom, AutoSize = false, Height = Px(84), Font = new Font("Segoe UI", 11f) };
        rbHead = new Label { Dock = DockStyle.Top, AutoSize = false, Height = Px(64), Font = new Font("Segoe UI", 15f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft,
            Text = "Start a check, then go play. It pings 4 times a second and catches the spikes and loss bursts that cause rubber-banding." };
        v.Controls.Add(rbGraph); v.Controls.Add(rbVerdict); v.Controls.Add(rbStats); v.Controls.Add(rbHead);
        return v;
    }

    Control BuildView3()
    {
        FlowLayoutPanel v = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(Px(4), Px(16), 0, Px(16)) };
        int W = Px(620);
        v.Controls.Add(new Label { Text = "Desync Killer", Font = new Font("Segoe UI", 30f, FontStyle.Bold), AutoSize = true });
        v.Controls.Add(new Label { Text = "Version " + AppVersion + "   |   made by saatuoi", ForeColor = Grey, AutoSize = true, Margin = new Padding(Px(4), 0, 0, Px(14)) });
        v.Controls.Add(new Label { Text = "Not a cheat: Desync Killer never touches your games. It doesn't change game traffic, fake your position or add lag. The simulator only runs inside this app. Game mode only changes Windows settings, and undoes them when you turn it off.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(Px(560), 0), Margin = new Padding(Px(4), 0, 0, Px(14)) });
        v.Controls.Add(new Label { Text = "A tool for seeing how network desync and rubber-banding happen, and for checking whether your own connection is the cause. Free and open source.", AutoSize = true, MaximumSize = new Size(W, 0), Font = new Font("Segoe UI", 11f), Margin = new Padding(Px(4), 0, 0, Px(6)) });
        v.Controls.Add(new Label { Text = "Follow my work", Font = new Font("Segoe UI", 15f, FontStyle.Bold), AutoSize = true, Margin = new Padding(Px(2), Px(22), 0, Px(10)) });
        for (int i = 0; i < Links.GetLength(0); i++)
        {
            string url = Links[i, 2];
            Button b = Btn(Links[i, 0] + "     " + Links[i, 1]);
            b.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            b.AutoSize = false; b.Width = Px(420); b.Height = Px(52);
            b.TextAlign = ContentAlignment.MiddleLeft; b.Padding = new Padding(Px(12), 0, 0, 0);
            b.Margin = new Padding(Px(4), 0, 0, Px(4));
            if (i == 0) { b.BackColor = RedC; b.ForeColor = Color.White; b.FlatAppearance.BorderColor = RedC; b.FlatAppearance.MouseOverBackColor = Color.FromArgb(220, 30, 65); }
            b.Click += (s, e) => OpenLink(url);
            v.Controls.Add(b);
            v.Controls.Add(new Label { Text = url, ForeColor = Grey, AutoSize = true, Margin = new Padding(Px(6), 0, 0, Px(12)) });
        }
        v.Controls.Add(new Label { Text = "Found a bug or have an idea? Message me on X or open an issue on GitHub.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(Px(4), Px(16), 0, 0) });
        return v;
    }

    void OpenLink(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { try { Clipboard.SetText(url); MessageBox.Show(this, "Couldn't open your browser, so the link was copied:\n" + url, "Desync Killer"); } catch { } }
    }

    Panel MakeStat(string caption, Color col, out Label big, out Label small)
    {
        Panel p = new Panel { Dock = DockStyle.Fill, Height = Px(96), Margin = new Padding(0, 0, Px(12), 0) };
        Label cap = new Label { Text = caption, ForeColor = Grey, Dock = DockStyle.Top, Height = Px(22) };
        big = new Label { Text = "-", ForeColor = col, Font = new Font("Segoe UI", 26f, FontStyle.Bold), Dock = DockStyle.Top, Height = Px(50) };
        small = new Label { Text = "", ForeColor = Grey, Dock = DockStyle.Top, Height = Px(22) };
        p.Controls.Add(small); p.Controls.Add(big); p.Controls.Add(cap);
        p.Paint += (s, e) => { using (Pen pen = new Pen(LineC)) e.Graphics.DrawLine(pen, 0, 0, p.Width, 0); };
        return p;
    }

    Label Heading(string t)
    {
        return new Label { Text = t, Font = new Font("Segoe UI", 13f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, Px(12), 0, Px(6)) };
    }

    Button Btn(string t)
    {
        Button b = new Button { Text = t, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = BG, MinimumSize = new Size(0, Px(34)), Margin = new Padding(0, 0, Px(6), Px(6)), Cursor = Cursors.Hand };
        b.ForeColor = Ink;
        b.FlatAppearance.BorderColor = Ink;
        b.FlatAppearance.BorderSize = 2;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(40, 40, 40);
        b.FlatAppearance.MouseDownBackColor = Color.FromArgb(64, 64, 64);
        return b;
    }

    FlowLayoutPanel Group()
    {
        return new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = new Padding(0) };
    }

    Label Note(string t, int W)
    {
        return new Label { Text = t, ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0) };
    }

    void BuildSide(FlowLayoutPanel side)
    {
        int W = Px(400);
        ToolTip tip = new ToolTip();

        // network (shared by both simulations)
        gNet = Group();
        gNet.Controls.Add(Heading("Network"));
        FlowLayoutPanel presets = new FlowLayoutPanel { AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(0, 0, 0, Px(6)) };
        for (int i = 0; i < PName.Length; i++)
        {
            int idx = i;
            Button b = Btn(PName[i]);
            b.FlatAppearance.BorderSize = 1;
            b.Click += (s, e) => { sim.Lat = PVal[idx, 0]; sim.Jit = PVal[idx, 1]; sim.Loss = PVal[idx, 2]; SyncUI(); SaveSettings(); };
            presets.Controls.Add(b);
        }
        gNet.Controls.Add(presets);
        for (int i = 0; i < SKey.Length; i++)
        {
            int idx = i;
            Panel row = new Panel { Width = W, Height = Px(38), Margin = new Padding(0) };
            Label name = new Label { Text = SName[i], AutoSize = false, Width = Px(105), Height = Px(30), Location = new Point(0, Px(4)), TextAlign = ContentAlignment.MiddleLeft };
            TrackBar tb = new TrackBar { Minimum = SMin[i] * SScale[i], Maximum = SMax[i] * SScale[i], TickStyle = TickStyle.None, AutoSize = false, Width = Px(184), Height = Px(32), Location = new Point(Px(105), Px(4)), BackColor = BG };
            TextBox v = new TextBox { Width = Px(64), Location = new Point(Px(292), Px(7)), TextAlign = HorizontalAlignment.Right, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), BackColor = Field, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle };
            Label unit = new Label { Text = SUnit[i], AutoSize = false, Width = Px(42), Height = Px(30), Location = new Point(Px(358), Px(4)), TextAlign = ContentAlignment.MiddleLeft, ForeColor = Grey };
            // typing a value: Enter or leaving the box applies it (clamped to the slider's range), Esc puts the old value back
            v.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { CommitBox(idx); e.SuppressKeyPress = true; DropFocus(); }
                else if (e.KeyCode == Keys.Escape) { SyncUI(); e.SuppressKeyPress = true; DropFocus(); }
            };
            v.Leave += (s, e) => CommitBox(idx);
            tb.ValueChanged += (s, e) =>
            {
                if (loading) return;
                SetVal(SKey[idx], (double)tb.Value / SScale[idx]);
                vals[SKey[idx]].Text = FmtBox(SKey[idx], GetVal(SKey[idx]));
                if (SKey[idx] == "rate") vals["rate"].ForeColor = GetVal("rate") > 8000 ? RedC : Ink; // red = overclocked
                SaveSettings();
            };
            row.Controls.Add(name); row.Controls.Add(tb); row.Controls.Add(v); row.Controls.Add(unit);
            bars[SKey[i]] = tb; vals[SKey[i]] = v;
            gNet.Controls.Add(row);
        }
        CheckBox oc = new CheckBox { Text = "Overclock: send rate up to 120,000 Hz", Checked = overclock, AutoSize = true, ForeColor = RedC, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), Margin = new Padding(Px(2), Px(2), 0, Px(8)), Cursor = Cursors.Hand };
        oc.CheckedChanged += (s2, e2) => { overclock = oc.Checked; SyncUI(); SaveSettings(); };
        gNet.Controls.Add(oc);
        {
            Panel row = new Panel { Width = W, Height = Px(36), Margin = new Padding(0, 0, 0, Px(4)) };
            row.Controls.Add(new Label { Text = "Drift changes", AutoSize = false, Width = Px(105), Height = Px(28), Location = new Point(0, Px(3)), TextAlign = ContentAlignment.MiddleLeft });
            ComboBox dc = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Px(215), Location = new Point(Px(105), Px(3)), Font = new Font("Segoe UI", 10f), BackColor = Field, ForeColor = Ink, FlatStyle = FlatStyle.Flat };
            dc.Items.AddRange(Sim.DriftModeNames);
            dc.SelectedIndex = Math.Max(0, Math.Min(Sim.DriftModeNames.Length - 1, sim.DriftMode));
            dc.SelectedIndexChanged += (s2, e2) => { sim.DriftMode = dc.SelectedIndex; SaveSettings(); };
            row.Controls.Add(dc);
            gNet.Controls.Add(row);
            Panel row2 = new Panel { Width = W, Height = Px(36), Margin = new Padding(0, 0, 0, Px(4)) };
            row2.Controls.Add(new Label { Text = "Direction", AutoSize = false, Width = Px(105), Height = Px(28), Location = new Point(0, Px(3)), TextAlign = ContentAlignment.MiddleLeft });
            ComboBox dd = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Px(215), Location = new Point(Px(105), Px(3)), Font = new Font("Segoe UI", 10f), BackColor = Field, ForeColor = Ink, FlatStyle = FlatStyle.Flat };
            dd.Items.AddRange(Sim.DriftDirNames);
            dd.SelectedIndex = Math.Max(0, Math.Min(Sim.DriftDirNames.Length - 1, sim.DriftDir));
            dd.SelectedIndexChanged += (s2, e2) => { sim.DriftDir = dd.SelectedIndex; SaveSettings(); };
            row2.Controls.Add(dd);
            gNet.Controls.Add(row2);
            Panel row3 = new Panel { Width = W, Height = Px(36), Margin = new Padding(0, 0, 0, Px(4)) };
            row3.Controls.Add(new Label { Text = "Min. delay", AutoSize = false, Width = Px(105), Height = Px(28), Location = new Point(0, Px(3)), TextAlign = ContentAlignment.MiddleLeft });
            ComboBox md = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Px(180), Location = new Point(Px(105), Px(3)), Font = new Font("Segoe UI", 9.5f), BackColor = Field, ForeColor = Ink, FlatStyle = FlatStyle.Flat };
            md.Items.AddRange(Sim.MinDelayNames);
            md.Items.Add("Custom (typed)");
            TextBox mdBox = new TextBox { Width = Px(64), Location = new Point(Px(292), Px(3)), TextAlign = HorizontalAlignment.Right, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), BackColor = Field, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle };
            bool mdBusy = false; // true while the list and box are being updated to match each other
            Action mdShow = () =>
            {
                mdBusy = true;
                int at = Array.IndexOf(Sim.MinDelays, sim.MinDelay);
                md.SelectedIndex = at >= 0 ? at : Sim.MinDelays.Length;
                mdBox.Text = FmtBox("lat", sim.MinDelay);
                mdBox.ForeColor = sim.MinDelay < 0.5 ? RedC : Ink; // red = faster than a real network
                mdBusy = false;
            };
            Action mdCommit = () =>
            {
                string t = mdBox.Text.Trim().ToLowerInvariant();
                if (t.EndsWith("ms")) t = t.Substring(0, t.Length - 2);
                double d;
                if (double.TryParse(t.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) && !double.IsNaN(d) && !double.IsInfinity(d))
                {
                    d = Math.Round(Math.Max(0, Math.Min(Sim.MinDelayMax, d)), 3);
                    if (d != sim.MinDelay) { lock (simLock) sim.MinDelay = d; SaveSettings(); }
                }
                mdShow();
            };
            md.SelectedIndexChanged += (s2, e2) =>
            {
                if (mdBusy) return;
                if (md.SelectedIndex >= Sim.MinDelays.Length) { mdBox.Focus(); mdBox.SelectAll(); return; } // Custom: type it in the box
                lock (simLock) sim.MinDelay = Sim.MinDelays[md.SelectedIndex];
                SaveSettings(); mdShow();
            };
            mdBox.KeyDown += (s2, e2) =>
            {
                if (e2.KeyCode == Keys.Enter) { mdCommit(); e2.SuppressKeyPress = true; DropFocus(); }
                else if (e2.KeyCode == Keys.Escape) { mdShow(); e2.SuppressKeyPress = true; DropFocus(); }
            };
            mdBox.Leave += (s2, e2) => mdCommit();
            mdShow();
            row3.Controls.Add(md); row3.Controls.Add(mdBox);
            row3.Controls.Add(new Label { Text = "ms", AutoSize = false, Width = Px(42), Height = Px(28), Location = new Point(Px(358), Px(1)), TextAlign = ContentAlignment.MiddleLeft, ForeColor = Grey });
            gNet.Controls.Add(row3);
            gNet.Controls.Add(Note("The fastest any packet can arrive. If Latency is lower than this, this wins. Below 0.5 ms is test-only: real networks can't get there.", W));
            driftNow = Note("", W); driftNow.Margin = new Padding(0, 0, 0, Px(4));
            gNet.Controls.Add(driftNow);
            cpuNow = Note("Simulation CPU: measuring...", W); cpuNow.Margin = new Padding(0, 0, 0, Px(4));
            gNet.Controls.Add(cpuNow);
        }
        side.Controls.Add(gNet);

        // fixes for the desync sim
        gFix0 = Group();
        gFix0.Controls.Add(Heading("Fixes on the fixed client"));
        for (int i = 0; i < FKey.Length; i++)
        {
            int idx = i;
            CheckBox cb = new CheckBox { Text = FName[i], AutoSize = true, Font = new Font("Segoe UI", 10f, FontStyle.Bold), Margin = new Padding(0, Px(2), 0, 0), Cursor = Cursors.Hand };
            cb.CheckedChanged += (s, e) => { if (loading) return; SetFix(FKey[idx], cb.Checked); SaveSettings(); };
            tip.SetToolTip(cb, FDesc[i]);
            Label d = new Label { Text = FDesc[i], ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W - Px(20), 0), Margin = new Padding(Px(18), 0, 0, Px(4)), Font = new Font("Segoe UI", 8.5f) };
            checks[FKey[i]] = cb;
            gFix0.Controls.Add(cb); gFix0.Controls.Add(d);
            if (FKey[i] == "pred")
            {
                Func<string, string[], int, Action<int>, ComboBox> pick = (label, items, sel, set) =>
                {
                    Panel row = new Panel { Width = W - Px(18), Height = Px(34), Margin = new Padding(Px(18), 0, 0, Px(2)) };
                    row.Controls.Add(new Label { Text = label, AutoSize = false, Width = Px(100), Height = Px(28), Location = new Point(0, Px(3)), TextAlign = ContentAlignment.MiddleLeft });
                    ComboBox c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Px(240), Location = new Point(Px(100), Px(3)), Font = new Font("Segoe UI", 10f), BackColor = Field, ForeColor = Ink, FlatStyle = FlatStyle.Flat };
                    c.Items.AddRange(items);
                    c.SelectedIndex = Math.Max(0, Math.Min(items.Length - 1, sel));
                    c.SelectedIndexChanged += (s2, e2) => { set(c.SelectedIndex); SaveSettings(); };
                    row.Controls.Add(c);
                    gFix0.Controls.Add(row);
                    return c;
                };
                pick("Method", Sim.PredNames, sim.PredMode, v => { sim.PredMode = v; });
                moveCombo = pick("Movement", Sim.MoveNames, sim.Move, v =>
                {
                    if (refreshingMoves) return;
                    if (v >= Sim.MoveNames.Length) // a saved wave: load it, then play it as "My wave"
                    {
                        string nm = (string)moveCombo.Items[v]; nm = nm.Substring(SavedPrefix.Length);
                        try { WaveFromText(File.ReadAllText(Path.Combine(WavesDir, nm + ".wave"))); if (wName != null) wName.Text = nm; } catch { }
                        v = 16;
                    }
                    lock (simLock) { sim.Move = v; sim.Reset(); acc = 0; }
                });
                pick("Saatuoi wave", Sim.SegSpeeds, sim.SegSpeed, v => { lock (simLock) { sim.SegSpeed = v; sim.Reset(); acc = 0; } });
                pick("Flip", Sim.FlipNames, sim.Flip, v => { sim.Flip = v; });
                pick("Distortion", Sim.DistNames, sim.Dist, v => { sim.Dist = v; });
                Func<string, double, Action<double>, TrackBar> pct = (label, val, set) =>
                {
                    Panel row = new Panel { Width = W - Px(20), Height = Px(34), Margin = new Padding(Px(18), 0, 0, Px(2)) };
                    row.Controls.Add(new Label { Text = label, AutoSize = false, Width = Px(100), Height = Px(28), Location = new Point(0, Px(3)), TextAlign = ContentAlignment.MiddleLeft });
                    TrackBar tb = new TrackBar { Minimum = 0, Maximum = 100, Value = (int)Math.Round(val * 100), TickStyle = TickStyle.None, AutoSize = false, Width = Px(190), Height = Px(30), Location = new Point(Px(100), Px(2)), BackColor = BG };
                    Label lv = new Label { Text = tb.Value + "%", AutoSize = false, Width = Px(60), Height = Px(28), Location = new Point(Px(292), Px(3)), TextAlign = ContentAlignment.MiddleRight, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
                    tb.ValueChanged += (s2, e2) => { set(tb.Value / 100.0); lv.Text = tb.Value + "%"; if (!loading) SaveSettings(); };
                    row.Controls.Add(tb); row.Controls.Add(lv);
                    gFix0.Controls.Add(row);
                    return tb;
                };
                momBar = pct("Momentum", sim.Momentum, v => { sim.Momentum = v; });
                bounceBar = pct("Bounce", sim.Bounce, v => { sim.Bounce = v; });
                gFix0.Controls.Add(new Label { Text = "Momentum: how heavy the player is (100% = about 0.4 s to reach a new speed). Bounce: how much they overshoot and wobble.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W - Px(20), 0), Margin = new Padding(Px(18), 0, 0, Px(4)), Font = new Font("Segoe UI", 8.5f) });
                predInfo = new Label { ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W - Px(20), 0), Margin = new Padding(Px(18), Px(2), 0, Px(6)), Font = new Font("Segoe UI", 8.5f) };
                gFix0.Controls.Add(predInfo);
            }
        }
        {
            gFix0.Controls.Add(Heading("Quad sender"));
            gFix0.Controls.Add(new Label { Text = "Tick the packets to send at the same time. The fixed client uses whichever copy arrives first.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W - Px(20), 0), Margin = new Padding(0, 0, 0, Px(4)), Font = new Font("Segoe UI", 8.5f) });
            Func<string, bool, Action<bool>, CheckBox> tick = (text, on, set) =>
            {
                CheckBox c = new CheckBox { Text = text, Checked = on, AutoSize = true, Font = new Font("Segoe UI", 10f, FontStyle.Bold), Margin = new Padding(0, Px(2), 0, Px(2)), Cursor = Cursors.Hand };
                c.CheckedChanged += (s2, e2) => { lock (simLock) set(c.Checked); if (!loading) SaveSettings(); };
                gFix0.Controls.Add(c);
                return c;
            };
            CheckBox q1 = tick("Small packet 1 (always on)", true, v => { });
            q1.AutoCheck = false; q1.ForeColor = Grey; q1.Cursor = Cursors.Default; q1.TabStop = false;
            CheckBox q2 = tick("Small packet 2", sim.Small2, v => { sim.Small2 = v; });
            CheckBox q3 = tick("Small packet 3", sim.Small3, v => { sim.Small3 = v; });
            CheckBox qj = tick("Jumbo packet", sim.Dual, v => { sim.Dual = v; });
            Button all4 = Btn("Tick all 4");
            all4.Margin = new Padding(0, Px(4), 0, Px(4));
            all4.Click += (s2, e2) => { q2.Checked = q3.Checked = qj.Checked = true; };
            gFix0.Controls.Add(all4);
            gFix0.Controls.Add(new Label { Text = "Small packets carry the latest update. Jumbo packets come less often but carry many recent updates. Over ~1500 bytes they get split, and losing any piece loses the whole packet.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W - Px(20), 0), Margin = new Padding(0, 0, 0, Px(4)), Font = new Font("Segoe UI", 8.5f) });
            Func<string, int, int, int, Func<int, string>, Action<int>, TrackBar> srow = (label, min, max, val, fmt, set) =>
            {
                Panel row = new Panel { Width = W - Px(20), Height = Px(34), Margin = new Padding(Px(18), 0, 0, Px(2)) };
                row.Controls.Add(new Label { Text = label, AutoSize = false, Width = Px(100), Height = Px(28), Location = new Point(0, Px(3)), TextAlign = ContentAlignment.MiddleLeft });
                TrackBar tb = new TrackBar { Minimum = min, Maximum = max, Value = Math.Max(min, Math.Min(max, val)), TickStyle = TickStyle.None, AutoSize = false, Width = Px(160), Height = Px(30), Location = new Point(Px(100), Px(2)), BackColor = BG };
                Label lv = new Label { Text = fmt(tb.Value), AutoSize = false, Width = Px(110), Height = Px(28), Location = new Point(Px(262), Px(3)), TextAlign = ContentAlignment.MiddleRight, Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
                tb.ValueChanged += (s2, e2) => { set(tb.Value); lv.Text = fmt(tb.Value); if (!loading) SaveSettings(); };
                row.Controls.Add(tb); row.Controls.Add(lv); gFix0.Controls.Add(row);
                return tb;
            };
            srow("Jumbo rate", 1, 200, (int)sim.JumboRate, v => v + " Hz", v => { sim.JumboRate = v; });
            srow("Jumbo carries", 2, 250, sim.JumboN, v => { int b = Sim.JumboBytes(v), pc = Sim.Pieces(b); return v + " updates" + (pc > 1 ? " (" + pc + " pieces)" : ""); }, v => { sim.JumboN = v; });
            jumboInfo = new Label { ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W - Px(20), 0), Margin = new Padding(Px(18), Px(2), 0, Px(4)), Font = new Font("Segoe UI", 8.5f) };
            gFix0.Controls.Add(jumboInfo);
            compareBtn = Btn("Compare 1 sender vs ticked");
            compareBtn.Margin = new Padding(Px(18), Px(4), 0, 0);
            compareBtn.Click += (s2, e2) => RunCompare();
            gFix0.Controls.Add(compareBtn);
            compareInfo = new Label { AutoSize = true, MaximumSize = new Size(W - Px(20), 0), Margin = new Padding(Px(18), Px(4), 0, Px(8)) };
            gFix0.Controls.Add(compareInfo);
        }
        side.Controls.Add(gFix0);

        // fixes for Me vs Server
        gFix1 = Group();
        gFix1.Controls.Add(Heading("Fixes against rubber-banding"));
        for (int i = 0; i < MKey.Length; i++)
        {
            int idx = i;
            CheckBox cb = new CheckBox { Text = MName[i], AutoSize = true, Font = new Font("Segoe UI", 10f, FontStyle.Bold), Margin = new Padding(0, Px(2), 0, 0), Cursor = Cursors.Hand, Checked = true };
            cb.CheckedChanged += (s, e) => { if (loading) return; SetMFix(MKey[idx], cb.Checked); SaveSettings(); };
            Label d = new Label { Text = MDesc[i], ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W - Px(20), 0), Margin = new Padding(Px(18), 0, 0, Px(4)), Font = new Font("Segoe UI", 8.5f) };
            checks1[MKey[i]] = cb;
            gFix1.Controls.Add(cb); gFix1.Controls.Add(d);
            if (MKey[i] == "inred")
            {
                Panel row = new Panel { Width = W - Px(20), Height = Px(36), Margin = new Padding(Px(18), 0, 0, Px(4)) };
                Label nl = new Label { Text = "Copies per packet", AutoSize = false, Width = Px(125), Height = Px(30), Location = new Point(0, Px(3)), TextAlign = ContentAlignment.MiddleLeft };
                TrackBar ct = new TrackBar { Minimum = 2, Maximum = 16000, LargeChange = 100, Value = Math.Max(2, Math.Min(16000, mvs.Copies)), TickStyle = TickStyle.None, AutoSize = false, Width = Px(180), Height = Px(30), Location = new Point(Px(125), Px(3)), BackColor = BG };
                Label cv = new Label { Text = "x" + ct.Value, AutoSize = false, Width = Px(60), Height = Px(30), Location = new Point(Px(310), Px(3)), TextAlign = ContentAlignment.MiddleRight, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
                ct.ValueChanged += (s2, e2) => { lock (simLock) mvs.Copies = ct.Value; cv.Text = "x" + ct.Value; if (!loading) SaveSettings(); };
                row.Controls.Add(nl); row.Controls.Add(ct); row.Controls.Add(cv);
                gFix1.Controls.Add(row);
            }
        }
        gFix1.Controls.Add(Note("Try it: set Packet loss to 10% and turn off \"Repeat recent inputs\" (or drop it to x2), or turn off Reconciliation to see the constant pull-back from latency alone.", W));
        side.Controls.Add(gFix1);

        gActs = Group();
        FlowLayoutPanel acts = new FlowLayoutPanel { AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(0, Px(10), 0, 0) };
        Button all = Btn("All fixes on");
        all.Click += (s, e) =>
        {
            if (mode == 1) { foreach (string k in MKey) if (k != "auto") SetMFix(k, true); }
            else sim.Sync = sim.Stale = sim.Pred = sim.Red = sim.Smooth = true;
            SyncUI(); SaveSettings();
        };
        pauseBtn = Btn("Pause");
        pauseBtn.Click += (s, e) => { paused = !paused; pauseBtn.Text = paused ? "Resume" : "Pause"; lastMs = sw.Elapsed.TotalMilliseconds; };
        Button reset = Btn("Reset");
        reset.Click += (s, e) => ResetSim(false);
        acts.Controls.Add(all); acts.Controls.Add(pauseBtn); acts.Controls.Add(reset);
        gActs.Controls.Add(acts);
        side.Controls.Add(gActs);

        // quick ping test (desync sim)
        gTest0 = Group();
        gTest0.Controls.Add(Heading("Test your real connection"));
        gTest0.Controls.Add(Note("Ping a server (your game server's IP is best) and load the results into the sliders.", W));
        FlowLayoutPanel pr = new FlowLayoutPanel { AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(0, Px(6), 0, 0), WrapContents = false };
        hostBox = new TextBox { Text = LoadedHost ?? "1.1.1.1", Width = Px(230), Font = new Font("Segoe UI", 11f), Margin = new Padding(0, Px(2), Px(8), 0), BackColor = Field, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle };
        pingBtn = Btn("Ping 20 times");
        pingBtn.Click += (s, e) => StartPing();
        hostBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; StartPing(); } };
        pr.Controls.Add(hostBox); pr.Controls.Add(pingBtn);
        gTest0.Controls.Add(pr);
        status = new Label { AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(0, Px(6), 0, Px(20)) };
        gTest0.Controls.Add(status);
        side.Controls.Add(gTest0);

        // rubber-band check
        gRB = Group();
        gRB.Controls.Add(Heading("Rubber-band check"));
        gRB.Controls.Add(Note("Ping your game server (or 1.1.1.1) while you actually play. Leave this window open in the background.", W));
        gRB.Controls.Add(new Label { Text = "Server address", AutoSize = true, Margin = new Padding(0, Px(10), 0, Px(2)) });
        rbHost = new TextBox { Text = LoadedRbHost ?? LoadedHost ?? "1.1.1.1", Width = Px(300), Font = new Font("Segoe UI", 11f), BackColor = Field, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle };
        gRB.Controls.Add(rbHost);
        gRB.Controls.Add(new Label { Text = "How long", AutoSize = true, Margin = new Padding(0, Px(10), 0, Px(2)) });
        rbDur = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Px(160), Font = new Font("Segoe UI", 10.5f), BackColor = Field, ForeColor = Ink, FlatStyle = FlatStyle.Flat };
        rbDur.Items.AddRange(new object[] { "1 minute", "2 minutes", "5 minutes", "10 minutes", "Until I stop it" });
        rbDur.SelectedIndex = loadedRbDur >= 0 && loadedRbDur <= 4 ? loadedRbDur : 1;
        rbDur.SelectedIndexChanged += (s, e) => SaveSettings();
        rbHost.Leave += (s, e) => SaveSettings();
        gRB.Controls.Add(rbDur);
        rbBtn = Btn("Start check");
        rbBtn.Margin = new Padding(0, Px(12), 0, 0);
        rbBtn.Click += (s, e) => ToggleRB();
        gRB.Controls.Add(rbBtn);
        FlowLayoutPanel saveRow = new FlowLayoutPanel { AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(0, Px(4), 0, 0) };
        Button saveBtn = Btn("Save report");
        saveBtn.FlatAppearance.BorderSize = 1;
        saveBtn.Click += (s, e) => SaveReport();
        Button logsBtn = Btn("Open saved logs");
        logsBtn.FlatAppearance.BorderSize = 1;
        logsBtn.Click += (s, e) => OpenDataDir();
        saveRow.Controls.Add(saveBtn); saveRow.Controls.Add(logsBtn);
        gRB.Controls.Add(saveRow);
        Label tipL = Note("Tip: run it once on Wi-Fi and once on a cable to compare.", W);
        tipL.Margin = new Padding(0, Px(4), 0, Px(20));
        gRB.Controls.Add(tipL);
        rbDur.SelectedIndexChanged += (s, e) => { if (!rb.Running) rbGraph.Invalidate(); };
        side.Controls.Add(gRB);
    }

    void SetMFix(string k, bool v)
    {
        switch (k)
        {
            case "rec": mvs.Reconcile = v; break;
            case "inred": mvs.InRed = v; break;
            case "msmooth": mvs.Smooth = v; break;
            default: mvs.Auto = v; break;
        }
    }
    bool GetMFix(string k)
    {
        switch (k) { case "rec": return mvs.Reconcile; case "inred": return mvs.InRed; case "msmooth": return mvs.Smooth; default: return mvs.Auto; }
    }

    void SetMode(int m)
    {
        mode = m;
        for (int i = 0; i < views.Length; i++) views[i].Visible = i == m;
        rootT.ColumnStyles[1].Width = m >= 3 ? 0 : Px(440);
        gNet.Visible = m < 2; gActs.Visible = m < 2;
        gFix0.Visible = m == 0; gTest0.Visible = m == 0;
        gFix1.Visible = m == 1; gRB.Visible = m == 2;
        if (m == GM) { gmRx = -1; RefreshApps(); RefreshAdvice(); }
        for (int i = 0; i < modeBtns.Length; i++)
        {
            modeBtns[i].BackColor = i == m ? Ink : BG;
            modeBtns[i].ForeColor = i == m ? BG : Ink;
        }
        lastMs = sw.Elapsed.TotalMilliseconds;
        if (m == 1) arena.Focus();
    }

    static string Fmt(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }
    // latency always shows three decimals ("24.125"), everything else only as many as it needs
    static string FmtBox(string k, double v) { return k == "lat" ? v.ToString("0.000", CultureInfo.InvariantCulture) : Fmt(v); }

    double GetVal(string k)
    {
        switch (k)
        {
            case "lat": return sim.Lat; case "jit": return sim.Jit; case "loss": return sim.Loss;
            case "rate": return sim.Rate; case "off": return sim.Off; default: return sim.Drift;
        }
    }
    void SetVal(string k, double v)
    {
        switch (k)
        {
            case "lat": sim.Lat = v; break; case "jit": sim.Jit = v; break; case "loss": sim.Loss = v; break;
            case "rate": sim.Rate = Math.Max(1, v); break; case "off": sim.Off = v; break; default: sim.Drift = v; break;
        }
    }
    bool GetFix(string k)
    {
        switch (k) { case "sync": return sim.Sync; case "stale": return sim.Stale; case "pred": return sim.Pred; case "red": return sim.Red; default: return sim.Smooth; }
    }
    void SetFix(string k, bool v)
    {
        switch (k) { case "sync": sim.Sync = v; break; case "stale": sim.Stale = v; break; case "pred": sim.Pred = v; break; case "red": sim.Red = v; break; default: sim.Smooth = v; break; }
    }

    // takes the text cursor out of a value box, so later key presses aren't typed into it
    Control focusRest; // a 1-pixel control that ignores typing; the keyboard rests here after Enter
    void DropFocus()
    {
        if (focusRest == null)
        {
            focusRest = new Control { Size = new Size(1, 1), Location = new Point(0, 0), TabStop = false, BackColor = RedC };
            Controls.Add(focusRest);
        }
        focusRest.Focus();
    }

    // apply a typed value from a slider's value box
    void CommitBox(int i)
    {
        if (loading) return;
        string k = SKey[i];
        string t = vals[k].Text.Trim().Replace(",", "").Replace(" ", "");
        foreach (string u in new[] { "ms/s", "ms", "%", "hz", "Hz", "HZ", "k" }) if (u != "k" && t.EndsWith(u)) { t = t.Substring(0, t.Length - u.Length); break; }
        double mul = 1;
        if (t.EndsWith("k") || t.EndsWith("K")) { mul = 1000; t = t.Substring(0, t.Length - 1); } // "120k" = 120000
        double d;
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && !double.IsNaN(d) && !double.IsInfinity(d))
        {
            d *= mul;
            int mx = k == "rate" ? (overclock ? 120000 : 8000) : SMax[i];
            d = Math.Round(Math.Max(SMin[i], Math.Min(mx, d)), 3); // boxes show three decimals at most
            if (Math.Abs(d - GetVal(k)) > 1e-9) { lock (simLock) SetVal(k, d); SaveSettings(); }
        }
        SyncUI(); // shows the value actually used (or the old one if the text wasn't a number)
    }

    void SyncUI()
    {
        loading = true;
        for (int i = 0; i < SKey.Length; i++)
        {
            int mx = SKey[i] == "rate" ? (overclock ? 120000 : 8000) : SMax[i];
            if (SKey[i] == "rate") bars["rate"].Maximum = mx;
            double v = Math.Max(SMin[i], Math.Min(mx, GetVal(SKey[i])));
            SetVal(SKey[i], v);
            bars[SKey[i]].Value = (int)Math.Round(v * SScale[i]);
            vals[SKey[i]].Text = FmtBox(SKey[i], v);
            if (SKey[i] == "rate") vals["rate"].ForeColor = v > 8000 ? RedC : Ink; // red = overclocked
        }
        foreach (string k in FKey) checks[k].Checked = GetFix(k);
        foreach (string k in MKey) checks1[k].Checked = GetMFix(k);
        loading = false;
    }

    // ---------- settings ----------
    string LoadedHost;
    void LoadSettings()
    {
        try
        {
            string from = File.Exists(settingsPath) ? settingsPath : oldSettingsPath; // keep settings from the old name
            if (!File.Exists(from)) return;
            foreach (string line in File.ReadAllLines(from))
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string k = line.Substring(0, eq), v = line.Substring(eq + 1);
                if (k == "host") { LoadedHost = v; continue; }
                if (k == "rbhost") { LoadedRbHost = v; continue; }
                if (Array.IndexOf(MKey, k) >= 0) { SetMFix(k, v == "1"); continue; }
                int iv;
                if (k == "copies" && int.TryParse(v, out iv)) { mvs.Copies = Math.Max(2, Math.Min(16000, iv)); continue; }
                if (k == "rbdur" && int.TryParse(v, out iv)) { loadedRbDur = iv; continue; }
                bool on = v == "1";
                if (k == "starthidden") { setStartHidden = on; continue; }
                if (k == "bgmonitor") { setBgMonitor = on; continue; }
                if (k == "closetotray") { setCloseToTray = on; continue; }
                if (k == "notify") { setNotify = on; continue; }
                if (k == "log") { setLog = on; continue; }
                if (k == "gmwifi") { gmWantWifi = on; continue; }
                if (k == "gmpause") { gmWantPause = on; continue; }
                if (k == "gmon") { gmRepair = on; continue; }
                if (k == "predmode" && int.TryParse(v, out iv)) { sim.PredMode = iv == 4 ? Sim.ADAPTIVE : Math.Max(0, Math.Min(3, iv)); continue; } // older versions
                if (k == "pred" && int.TryParse(v, out iv)) { sim.PredMode = iv == 5 ? Sim.ADAPTIVE : Math.Max(0, Math.Min(4, iv)); continue; } // version 1.7
                if (k == "pred3" && int.TryParse(v, out iv)) { sim.PredMode = iv == 6 ? Sim.ADAPTIVE : Math.Max(0, Math.Min(5, iv)); continue; } // version 3.1 and earlier
                if (k == "pred4" && int.TryParse(v, out iv)) { sim.PredMode = iv == 7 ? Sim.ADAPTIVE : Math.Max(0, Math.Min(6, iv)); continue; } // version 3.7 and earlier
                if (k == "pred5" && int.TryParse(v, out iv)) { sim.PredMode = iv == 8 ? Sim.ADAPTIVE : Math.Max(0, Math.Min(7, iv)); continue; } // version 3.8
                if (k == "pred6" && int.TryParse(v, out iv)) { sim.PredMode = iv == 9 ? Sim.ADAPTIVE : Math.Max(0, Math.Min(8, iv)); continue; } // version 3.9 to 4.2
                if (k == "pred7" && int.TryParse(v, out iv)) { sim.PredMode = iv == 10 ? Sim.ADAPTIVE : Math.Max(0, Math.Min(9, iv)); continue; } // version 4.3 and 4.4
                if (k == "pred8" && int.TryParse(v, out iv)) { sim.PredMode = Math.Max(0, Math.Min(Sim.ADAPTIVE, iv)); continue; }
                if (k == "dodge") { sim.Move = on ? 1 : 0; continue; }
                if (k == "overclock") { overclock = on; continue; }
                if (k == "multicore") { Sim.MultiCore = on; continue; }
                if (k == "small2") { sim.Small2 = on; continue; }
                if (k == "small3") { sim.Small3 = on; continue; }
                if (k == "dual") { sim.Dual = on; continue; }
                if (k == "jumborate" && int.TryParse(v, out iv)) { sim.JumboRate = Math.Max(1, Math.Min(200, iv)); continue; }
                if (k == "jumbon" && int.TryParse(v, out iv)) { sim.JumboN = Math.Max(2, Math.Min(250, iv)); continue; }
                double dv;
                if (k == "momentum" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out dv)) { sim.Momentum = Math.Max(0, Math.Min(1, dv)); continue; }
                if (k == "bounce" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out dv)) { sim.Bounce = Math.Max(0, Math.Min(1, dv)); continue; }
                if (k == "mywave") { WaveFromText(v.Replace("|", "\n")); continue; }
                if (k == "mindelay") { double dd; if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out dd) && dd >= 0 && dd <= Sim.MinDelayMax) sim.MinDelay = Math.Round(dd, 3); continue; }
                if (k == "driftdir" && int.TryParse(v, out iv)) { sim.DriftDir = Math.Max(0, Math.Min(2, iv)); continue; }
                if (k == "driftmode" && int.TryParse(v, out iv)) { sim.DriftMode = Math.Max(0, Math.Min(Sim.DriftModeNames.Length - 1, iv)); continue; }
                if (k == "dist" && int.TryParse(v, out iv)) { sim.Dist = Math.Max(0, Math.Min(Sim.DistNames.Length - 1, iv)); continue; }
                if (k == "segflip" && int.TryParse(v, out iv)) { sim.Flip = Math.Max(0, Math.Min(Sim.FlipNames.Length - 1, iv)); continue; }
                if (k == "segspeed" && int.TryParse(v, out iv)) { sim.SegSpeed = Math.Max(0, Math.Min(Sim.SegSpeeds.Length - 1, iv)); continue; }
                if (k == "move" && int.TryParse(v, out iv)) { sim.Move = Math.Max(0, Math.Min(Sim.MoveNames.Length - 1, iv)); continue; }
                if (Array.IndexOf(FKey, k) >= 0) { SetFix(k, v == "1"); continue; }
                double d;
                if (Array.IndexOf(SKey, k) >= 0 && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) SetVal(k, d);
            }
        }
        catch { }
    }
    void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
            List<string> lines = new List<string>();
            foreach (string k in SKey) lines.Add(k + "=" + GetVal(k).ToString(CultureInfo.InvariantCulture));
            foreach (string k in FKey) lines.Add(k + "=" + (GetFix(k) ? "1" : "0"));
            if (hostBox != null) lines.Add("host=" + hostBox.Text.Trim());
            foreach (string k in MKey) lines.Add(k + "=" + (GetMFix(k) ? "1" : "0"));
            lines.Add("copies=" + mvs.Copies);
            if (rbHost != null) lines.Add("rbhost=" + rbHost.Text.Trim());
            if (rbDur != null) lines.Add("rbdur=" + rbDur.SelectedIndex);
            lines.Add("starthidden=" + (setStartHidden ? "1" : "0"));
            lines.Add("bgmonitor=" + (setBgMonitor ? "1" : "0"));
            lines.Add("closetotray=" + (setCloseToTray ? "1" : "0"));
            lines.Add("notify=" + (setNotify ? "1" : "0"));
            lines.Add("log=" + (setLog ? "1" : "0"));
            lines.Add("gmwifi=" + (gmWantWifi ? "1" : "0"));
            lines.Add("gmpause=" + (gmWantPause ? "1" : "0"));
            lines.Add("gmon=" + (gmRepair ? "1" : "0"));
            lines.Add("pred8=" + sim.PredMode);
            lines.Add("move=" + sim.Move);
            lines.Add("segspeed=" + sim.SegSpeed);
            lines.Add("segflip=" + sim.Flip);
            lines.Add("dist=" + sim.Dist);
            lines.Add("driftmode=" + sim.DriftMode);
            lines.Add("driftdir=" + sim.DriftDir);
            lines.Add("mindelay=" + sim.MinDelay.ToString(CultureInfo.InvariantCulture));
            lines.Add("overclock=" + (overclock ? "1" : "0"));
            lines.Add("multicore=" + (Sim.MultiCore ? "1" : "0"));
            lines.Add("small2=" + (sim.Small2 ? "1" : "0"));
            lines.Add("small3=" + (sim.Small3 ? "1" : "0"));
            lines.Add("dual=" + (sim.Dual ? "1" : "0"));
            lines.Add("jumborate=" + (int)sim.JumboRate);
            lines.Add("jumbon=" + sim.JumboN);
            lines.Add("momentum=" + sim.Momentum.ToString(CultureInfo.InvariantCulture));
            lines.Add("bounce=" + sim.Bounce.ToString(CultureInfo.InvariantCulture));
            lines.Add("mywave=" + WaveToText("").Replace("\r\n", "|").Replace("\n", "|"));
            File.WriteAllLines(settingsPath, lines.ToArray());
        }
        catch { }
    }

    // ---------- real ping ----------
    void StartPing()
    {
        string host = hostBox.Text.Trim();
        if (host.Length == 0) { status.Text = "Type a server address or IP first."; return; }
        pingBtn.Enabled = false;
        SaveSettings();
        Thread th = new Thread(() =>
        {
            List<double> rtts = new List<double>();
            int fails = 0;
            using (Ping p = new Ping())
            {
                for (int i = 0; i < 20; i++)
                {
                    try
                    {
                        PingReply r = p.Send(host, 1000);
                        if (r.Status == IPStatus.Success) rtts.Add(r.RoundtripTime); else fails++;
                    }
                    catch { fails++; }
                    int done = i + 1;
                    try { BeginInvoke((Action)(() => status.Text = "Pinging " + host + "...  " + done + "/20")); } catch { }
                    Thread.Sleep(150);
                }
            }
            try { BeginInvoke((Action)(() => FinishPing(host, rtts, fails))); } catch { }
        });
        th.IsBackground = true;
        th.Start();
    }

    void FinishPing(string host, List<double> rtts, int fails)
    {
        pingBtn.Enabled = true;
        if (rtts.Count < 3)
        {
            status.Text = "Could not reach " + host + ". It may block ping, or the address is wrong. Try 1.1.1.1 or 8.8.8.8.";
            return;
        }
        double jit = 0;
        for (int i = 1; i < rtts.Count; i++) jit += Math.Abs(rtts[i] - rtts[i - 1]);
        jit /= rtts.Count - 1;
        List<double> sorted = new List<double>(rtts); sorted.Sort();
        double min = sorted[0], med = sorted[sorted.Count / 2];
        double loss = Math.Round(fails / 20.0 * 100 * 2) / 2;
        sim.Lat = Math.Round(min / 2);
        sim.Jit = Math.Max(1, Math.Round((med - min) / 2 + jit / 2));
        sim.Loss = Math.Min(30, loss);
        SyncUI(); SaveSettings();
        string verdict;
        if (loss > 1) verdict = "Packet loss is high. Try a cable, then contact your internet provider.";
        else if (jit > 30) verdict = "Jitter is high. A cable instead of Wi-Fi usually fixes this.";
        else if (med > 100) verdict = "Latency is high. Pick a closer server region if the game allows it.";
        else verdict = "This connection looks healthy.";
        status.Text = host + ": " + Math.Round(med) + " ms round trip (best " + Math.Round(min) + " ms), jitter about " + Math.Round(jit) +
                      " ms, " + Fmt(loss) + "% lost. Loaded into the sliders.\r\n" + verdict;
    }

    // ---------- loop ----------
    // ---------- multicore: the simulation runs on its own thread, so the window and the simulation use different cores ----------
    readonly object simLock = new object();
    Thread simThread; volatile bool stopSim, simActive; volatile int simMode;

    void SimLoop()
    {
        Stopwatch w = Stopwatch.StartNew();
        double last = 0, acc2 = 0, frameAcc = 0;
        while (!stopSim)
        {
            double now = w.Elapsed.TotalMilliseconds, dt = Math.Min(now - last, 50);
            last = now;
            if (Sim.MultiCore && simActive && !paused)
            {
                long t0 = Stopwatch.GetTimestamp();
                lock (simLock)
                {
                    acc2 += dt; frameAcc += dt;
                    while (acc2 >= 2) { if (simMode == 0) sim.Step(2); else mvs.Step(2); acc2 -= 2; }
                    if (frameAcc >= 16) { if (simMode == 0) sim.Frame(frameAcc); else mvs.Frame(frameAcc); frameAcc = 0; }
                }
                Interlocked.Add(ref simTicks, Stopwatch.GetTimestamp() - t0);
            }
            else { acc2 = 0; frameAcc = 0; }
            Thread.Sleep(1);
        }
    }

    // runs several simulations at once, spread across all cores: half with one stream, half with two
    // live numbers for the quad sender checklist
    string SenderInfo()
    {
        Func<int, int, string> pct = (a, b) => (b > 0 ? 100.0 * a / b : 0).ToString("0", CultureInfo.InvariantCulture) + "%";
        string t = new[] { "Single", "Dual", "Triple", "Quad" }[sim.Senders - 1] + " sender: " + sim.Senders + " of 4 on.";
        bool[] on = { sim.Small2, sim.Small3 };
        for (int i = 0; i < 2; i++)
            if (on[i]) t += "\r\nSmall " + (i + 2) + ": " + pct(sim.CopyLost[i], sim.CopySent[i]) + " lost, arrived first " + pct(sim.CopyFirst[i], sim.CopySent[i]) + " of the time";
        if (sim.Dual) t += "\r\nJumbo: " + Sim.JumboBytes(sim.JumboN) + " bytes, " + pct(sim.JumboLost, sim.JumboSent) + " lost, " + sim.JumboFirst + " updates arrived first by jumbo";
        return t;
    }

    void RunCompare()
    {
        Sim template; lock (simLock) template = sim.CopySettings(1);
        int senders = template.Senders;
        if (senders == 1) { compareInfo.ForeColor = Ink; compareInfo.Text = "Tick at least one more packet first."; return; }
        int runs = Math.Max(12, Math.Min(32, Environment.ProcessorCount * 4)) / 2 * 2;
        compareBtn.Enabled = false;
        compareInfo.Text = "Running " + runs + " simulations (60 s each) on " + Environment.ProcessorCount + " cores...";
        Thread th = new Thread(() =>
        {
            Stopwatch w = Stopwatch.StartNew();
            double[] err = new double[runs], naive = new double[runs];
            Parallel.For(0, runs, i =>
            {
                Sim s = template.CopySettings(1000 + i * 7919);
                if (i % 2 == 0) s.Dual = s.Small2 = s.Small3 = false; // half the runs use small packet 1 alone
                double f = 0, nv = 0; int n = 0;
                for (int k = 0; k < 30000; k++)
                {
                    s.Step(2);
                    if (k % 8 == 0) { s.Frame(16); if (k > 2500 && s.Samples.Count > 0) { Sample x = s.Samples[s.Samples.Count - 1]; f += x.F; nv += x.N; n++; } }
                }
                err[i] = n > 0 ? f / n : 0; naive[i] = n > 0 ? nv / n : 0;
            });
            double one = 0, two = 0; for (int i = 0; i < runs; i++) { if (i % 2 == 1) two += err[i]; else one += err[i]; }
            one /= runs / 2; two /= runs / 2;
            double secs = w.Elapsed.TotalSeconds;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    compareBtn.Enabled = true;
                    double gain = one > 0 ? (1 - two / one) * 100 : 0;
                    compareInfo.ForeColor = gain > 2 ? Color.FromArgb(80, 200, 120) : gain < -2 ? RedC : Ink;
                    compareInfo.Text = "1 sender: " + one.ToString("0.0", CultureInfo.InvariantCulture) + " ms   |   " + senders + " senders: " + two.ToString("0.0", CultureInfo.InvariantCulture) + " ms\r\n"
                        + (Math.Abs(gain) <= 2 ? "About the same." : gain > 0 ? senders + " senders are " + gain.ToString("0") + "% better." : senders + " senders are " + (-gain).ToString("0") + "% worse.")
                        + "  (" + runs + " runs on " + Environment.ProcessorCount + " cores in " + secs.ToString("0.0", CultureInfo.InvariantCulture) + " s)";
                }));
            }
            catch { }
        });
        th.IsBackground = true; th.Start();
    }

    void ResetSim(bool both)
    {
        lock (simLock) { if (both || mode != 1) sim.Reset(); if (both || mode == 1) mvs.Reset(); acc = 0; }
    }

    // ---------- CPU warning: how much of one core the simulation uses ----------
    long simTicks; double cpuWinStart = -1, simLoad; int highCount; double dismissedRate = -1;
    public static double CpuWarnPct = 40; // warn above this % of one CPU core
    Panel cpuWarn; Label cpuWarnText, cpuNow;

    void CheckCpu(double now)
    {
        if (cpuWinStart < 0) { cpuWinStart = now; simTicks = 0; return; }
        if (now - cpuWinStart < 1000) return;
        simLoad = 100.0 * Interlocked.Exchange(ref simTicks, 0) / Stopwatch.Frequency * 1000 / (now - cpuWinStart);
        cpuWinStart = now;
        if (cpuNow != null) cpuNow.Text = "Simulation CPU: " + simLoad.ToString("0", CultureInfo.InvariantCulture) + "% of one core" + (simLoad > CpuWarnPct ? "  (high)" : "")
            + (Sim.MultiCore ? "  |  multicore on: " + Environment.ProcessorCount + " cores" : "  |  single core");
        if ((mode == 0 || mode == 1) && !paused && simLoad > CpuWarnPct) highCount++; else highCount = 0;
        if (highCount >= 2 && sim.Rate != dismissedRate && (cpuWarn == null || !cpuWarn.Visible)) ShowCpuWarning();
    }

    void ShowCpuWarning()
    {
        if (cpuWarn == null)
        {
            cpuWarn = new Panel { BackColor = Color.FromArgb(120, 0, 20), Size = new Size(Px(560), Px(230)), Anchor = AnchorStyles.None };
            Label t = new Label { Text = "High CPU usage", ForeColor = Color.White, Font = new Font("Segoe UI", 18f, FontStyle.Bold), AutoSize = true, Location = new Point(Px(20), Px(16)) };
            cpuWarnText = new Label { ForeColor = Color.White, Font = new Font("Segoe UI", 10f), AutoSize = false, Location = new Point(Px(20), Px(58)), Size = new Size(Px(520), Px(100)) };
            Button lower = Btn("Lower to 1600 Hz"); lower.BackColor = Color.White; lower.ForeColor = Color.FromArgb(120, 0, 20); lower.FlatAppearance.BorderColor = Color.White;
            lower.Location = new Point(Px(20), Px(170));
            lower.Click += (s2, e2) => { sim.Rate = 1600; SyncUI(); SaveSettings(); cpuWarn.Visible = false; highCount = 0; };
            Button keep = Btn("Keep going"); keep.BackColor = Color.FromArgb(120, 0, 20); keep.ForeColor = Color.White; keep.FlatAppearance.BorderColor = Color.White;
            keep.Location = new Point(Px(200), Px(170));
            keep.Click += (s2, e2) => { dismissedRate = sim.Rate; cpuWarn.Visible = false; highCount = 0; };
            cpuWarn.Controls.Add(t); cpuWarn.Controls.Add(cpuWarnText); cpuWarn.Controls.Add(lower); cpuWarn.Controls.Add(keep);
            Controls.Add(cpuWarn);
        }
        cpuWarnText.Text = "The simulation is using about " + simLoad.ToString("0", CultureInfo.InvariantCulture) + "% of one CPU core at " + Fmt(sim.Rate) + " Hz send rate. "
            + "That can slow down your PC or a game running at the same time.\r\n\r\nReal games send 20 to 128 updates a second, and above a few hundred Hz the results barely change.";
        cpuWarn.Location = new Point((ClientSize.Width - cpuWarn.Width) / 2, (ClientSize.Height - cpuWarn.Height) / 2);
        cpuWarn.Visible = true;
        cpuWarn.BringToFront();
    }

    void Tick(object s, EventArgs e)
    {
        double now = sw.Elapsed.TotalMilliseconds;
        double dt = Math.Min(now - lastMs, 50);
        lastMs = now;
        if (++trayTick % 60 == 0) UpdateTray();
        simActive = Visible && (mode == 0 || mode == 1); simMode = mode;
        if (!Visible) return; // hidden in the tray: only the connection watcher runs
        CheckCpu(now);
        if (mode == 0)
        {
            if (!paused && !Sim.MultiCore) // single-core mode: simulate here, on the window's thread
            {
                long t0 = Stopwatch.GetTimestamp();
                acc += dt;
                while (acc >= 2) { sim.Step(2); acc -= 2; }
                sim.Frame(dt);
                simTicks += Stopwatch.GetTimestamp() - t0;
            }
            track.Invalidate(); chart.Invalidate();
            if (++statTick % 25 == 0) UpdateStats();
        }
        else if (mode == 1)
        {
            PollKeys();
            if (!paused && !Sim.MultiCore) // single-core mode: simulate here, on the window's thread
            {
                long t0 = Stopwatch.GetTimestamp();
                acc += dt;
                while (acc >= 2) { mvs.Step(2); acc -= 2; }
                mvs.Frame(dt);
                simTicks += Stopwatch.GetTimestamp() - t0;
            }
            arena.Invalidate();
            if (++statTick % 25 == 0) UpdateMvsStats();
        }
        else if (mode == 2)
        {
            if (++statTick % 16 == 0) { rbGraph.Invalidate(); UpdateRBStats(); }
        }
        else if (mode == GM)
        {
            if (++statTick % 64 == 0) { UpdateSpeed(); if (gmOn) { string t = PauseText(); if (gmPauseLbl.Text != t) gmPauseLbl.Text = t; } }
        }
    }

    // ---------- keyboard for Me vs Server ----------
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    bool prevDash;
    static bool Down(int vk) { try { return (GetAsyncKeyState(vk) & 0x8000) != 0; } catch { return false; } }

    void PollKeys()
    {
        if (Form.ActiveForm != this || hostBox.Focused || rbHost.Focused) { mvs.Manual = false; return; }
        double dx = 0, dy = 0;
        if (Down(0x41) || Down(0x25)) dx -= 1;
        if (Down(0x44) || Down(0x27)) dx += 1;
        if (Down(0x57) || Down(0x26)) dy -= 1;
        if (Down(0x53) || Down(0x28)) dy += 1;
        bool dash = Down(0x20) || Down(0x10);
        if (dash && !prevDash) mvs.KDash = true;
        prevDash = dash;
        mvs.KDx = dx; mvs.KDy = dy;
        mvs.Manual = dx != 0 || dy != 0 || dash;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (mode == 1 && !hostBox.Focused && !rbHost.Focused)
        {
            Keys k = keyData & Keys.KeyCode;
            if (k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || k == Keys.Space) return true; // don't move sliders or click buttons
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void UpdateMvsStats() { lock (simLock) UpdateMvsStatsNow(); }
    void UpdateMvsStatsNow()
    {
        double big = 0; foreach (double[] p in mvs.Pulls) big = Math.Max(big, p[1]);
        double mins = Math.Max(0.1, Math.Min(60000, mvs.T) / 60000);
        mvPulls.Text = Math.Round(mvs.Pulls.Count / mins).ToString();
        mvBig.Text = Math.Round(big / MvS.Speed) + " ms";
        double g = 0; foreach (double[] x in mvs.Gaps) g += x[1];
        g = mvs.Gaps.Count > 0 ? g / mvs.Gaps.Count : 0;
        mvGap.Text = Math.Round(g / MvS.Speed) + " ms";
        mvDrop.Text = "inputs the server never got: " + mvs.Dropped;
        double rate = mvs.Pulls.Count / mins;
        if (!mvs.Reconcile) mvHead.Text = "No reconciliation: every server update drags you back to where you were one round trip ago.";
        else if (rate > 20) mvHead.Text = "Heavy rubber-banding: lost or late inputs mean the server never saw some of your moves.";
        else if (rate > 4) mvHead.Text = "Some rubber-banding: occasional lost inputs pull you back.";
        else mvHead.Text = "Smooth: the server agrees with where you think you are.";
    }

    void PaintArena(object sender, PaintEventArgs e) { lock (simLock) PaintArenaNow(sender, e); }
    void PaintArenaNow(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = arena.ClientSize.Width, h = arena.ClientSize.Height;
        float sc = (float)Math.Min((w - 8) / MvS.AW, (h - 8) / MvS.AH);
        if (sc <= 0) return;
        float ox = (w - (float)MvS.AW * sc) / 2, oy = (h - (float)MvS.AH * sc) / 2;
        Func<double, double, PointF> P = (x, y) => new PointF(ox + (float)x * sc, oy + (float)y * sc);

        using (SolidBrush fl = new SolidBrush(Color.FromArgb(22, 22, 22))) g.FillRectangle(fl, ox, oy, (float)MvS.AW * sc, (float)MvS.AH * sc);
        using (Pen grid = new Pen(Color.FromArgb(34, 34, 34)))
        {
            for (int x = 0; x <= 800; x += 50) g.DrawLine(grid, P(x, 0), P(x, MvS.AH));
            for (int y = 0; y <= 500; y += 50) g.DrawLine(grid, P(0, y), P(MvS.AW, y));
        }
        using (Pen border = new Pen(LineC, 2)) g.DrawRectangle(border, ox, oy, (float)MvS.AW * sc, (float)MvS.AH * sc);

        PointF me = P(mvs.Cx + mvs.VisX, mvs.Cy + mvs.VisY), srv = P(mvs.Sx, mvs.Sy);
        float r = 26 * sc;

        // pull-back flash
        double since = mvs.T - mvs.FlashT;
        if (since < 400)
        {
            int a = (int)(220 * (1 - since / 400));
            using (Pen fp = new Pen(Color.FromArgb(a, 255, 200, 60), 4 * S) { DashStyle = DashStyle.Dash, EndCap = LineCap.ArrowAnchor })
                g.DrawLine(fp, P(mvs.FX0, mvs.FY0), P(mvs.FX1, mvs.FY1));
            using (Font f = new Font("Segoe UI", 11f, FontStyle.Bold)) using (SolidBrush b = new SolidBrush(Color.FromArgb(a, 255, 200, 60)))
                g.DrawString("PULLED BACK", f, b, P(mvs.FX0, mvs.FY0).X + r, P(mvs.FX0, mvs.FY0).Y - r * 1.6f);
        }

        // gap line with end ticks, like a measurement
        float dx = srv.X - me.X, dy = srv.Y - me.Y, d = (float)Math.Sqrt(dx * dx + dy * dy);
        if (d > 2 * r + 6)
        {
            float ux = dx / d, uy = dy / d;
            PointF a0 = new PointF(me.X + ux * (r + 4), me.Y + uy * (r + 4)), a1 = new PointF(srv.X - ux * (r + 4), srv.Y - uy * (r + 4));
            using (Pen lp = new Pen(RedC, 2 * S))
            {
                g.DrawLine(lp, a0, a1);
                float tx = -uy * 7 * S, ty = ux * 7 * S;
                g.DrawLine(lp, a0.X - tx, a0.Y - ty, a0.X + tx, a0.Y + ty);
                g.DrawLine(lp, a1.X - tx, a1.Y - ty, a1.X + tx, a1.Y + ty);
            }
            double gapMs = Math.Sqrt(Math.Pow(mvs.Cx + mvs.VisX - mvs.Sx, 2) + Math.Pow(mvs.Cy + mvs.VisY - mvs.Sy, 2)) / MvS.Speed;
            using (Font f = new Font("Segoe UI", 9.5f, FontStyle.Bold)) using (SolidBrush b = new SolidBrush(RedC))
                g.DrawString(Math.Round(gapMs) + " ms", f, b, (a0.X + a1.X) / 2 + 6, (a0.Y + a1.Y) / 2 - 18 * S);
        }

        StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using (SolidBrush pink = new SolidBrush(Color.FromArgb(255, 143, 128)))
        using (SolidBrush red = new SolidBrush(Color.FromArgb(200, 24, 10)))
        using (SolidBrush white = new SolidBrush(Color.White))
        using (Font f1 = new Font("Segoe UI", Math.Max(9f, r * 0.5f), FontStyle.Bold, GraphicsUnit.Pixel))
        {
            g.FillEllipse(pink, srv.X - r, srv.Y - r, 2 * r, 2 * r);
            g.DrawString("Server", f1, white, srv.X, srv.Y, sf);
            g.FillEllipse(red, me.X - r, me.Y - r, 2 * r, 2 * r);
            g.DrawString("Me", f1, white, me.X, me.Y, sf);
        }
        using (Font f = new Font("Segoe UI", 9f)) using (SolidBrush b = new SolidBrush(Grey))
            g.DrawString(mvs.Manual ? "You're in control" : (mvs.Auto ? "Auto-dodge bot playing - press WASD / arrows + Space to take over" : "Press WASD / arrows to move, Space to dodge"), f, b, ox + 8, oy + 6);
    }

    // ---------- rubber-band check ----------
    void ToggleRB()
    {
        if (rb.Running) { rb.Running = false; rbBtn.Text = "Start check"; return; }
        StartRB(rbHost.Text.Trim(), rbDur.SelectedIndex);
    }

    void StartRB(string host, int idx)
    {
        if (rb.Running) return;
        if (host.Length == 0) { rbVerdict.Text = "Type a server address first."; return; }
        idx = Math.Max(0, Math.Min(4, idx));
        int[] secs = { 60, 120, 300, 600, 0 };
        int interval = idx == 4 ? 1000 : 250;
        string log = setLog ? Path.Combine(DataDir, "ping-log-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".csv") : null;
        rbBtn.Text = "Stop";
        rbHead.Text = "Checking " + host + (idx == 4 ? " until you stop it" : "") + "... go play, this keeps running in the background.";
        rbVerdict.Text = "";
        rb.Start(host, secs[idx], interval, log, () =>
        {
            try { BeginInvoke((Action)(() => { rbBtn.Text = "Start check"; UpdateRBStats(); rbGraph.Invalidate(); })); } catch { }
        });
    }

    static string FmtDur(double secs)
    {
        TimeSpan t = TimeSpan.FromSeconds(Math.Round(secs));
        return t.TotalHours >= 1 ? (int)t.TotalHours + "h " + t.Minutes.ToString("00") + "m" : t.Minutes + "m " + t.Seconds.ToString("00") + "s";
    }

    void OpenDataDir()
    {
        try { Directory.CreateDirectory(DataDir); Process.Start("explorer.exe", "\"" + DataDir + "\""); } catch { }
    }

    void SaveReport()
    {
        List<double> all;
        lock (rb.Lk) all = new List<double>(rb.Rtt);
        if (all.Count == 0) { rbVerdict.Text = "Run a check first, then save the report."; return; }
        try
        {
            Directory.CreateDirectory(DataDir);
            string path = Path.Combine(DataDir, "report-" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + ".txt");
            List<string> L = new List<string>();
            L.Add("Desync Killer " + AppVersion + " - Rubber-band check report");
            L.Add("Server:  " + rb.Host);
            L.Add("Started: " + rb.Started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            L.Add("Saved:   " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            L.Add("");
            L.Add(rbStats.Text.Replace("   |   ", "\r\n"));
            L.Add("");
            L.Add("What it means:");
            L.Add(rbVerdict.Text);
            L.Add("");
            L.Add("Samples, one every " + rb.IntervalMs + " ms (ping in ms, \"lost\" = no reply):");
            foreach (double v in all) L.Add(v < 0 ? "lost" : v.ToString(CultureInfo.InvariantCulture));
            File.WriteAllLines(path, L.ToArray());
            try { Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }
            rbHead.Text = "Report saved to Documents\\Desync Killer.";
        }
        catch (Exception ex) { rbVerdict.Text = "Couldn't save the report: " + ex.Message; }
    }

    void UpdateRBStats()
    {
        List<double> all;
        lock (rb.Lk) all = new List<double>(rb.Rtt);
        if (all.Count == 0) return;
        List<double> ok = new List<double>();
        int lost = 0, bursts = 0, run = 0, spikes = 0;
        double jit = 0; int jn = 0; double prev = -1;
        foreach (double v in all)
        {
            if (v < 0) { lost++; run++; if (run == 2) bursts++; prev = -1; continue; }
            run = 0; ok.Add(v);
            if (prev >= 0) { jit += Math.Abs(v - prev); jn++; }
            prev = v;
        }
        if (jn > 0) jit /= jn;
        double lossPct = 100.0 * lost / all.Count;
        double secsDone = all.Count * rb.IntervalMs / 1000.0, totalSecs = rb.Done * rb.IntervalMs / 1000.0;
        string prog = rb.Total == 0
            ? (rb.Running ? "Running for " : "Stopped after ") + FmtDur(totalSecs) + (totalSecs > secsDone + 1 ? " (stats: last 10 min)" : "")
            : (rb.Running ? Math.Round(totalSecs) + " of " + rb.Total * rb.IntervalMs / 1000 + " s" : "Finished: " + Math.Round(totalSecs) + " s");
        if (ok.Count == 0)
        {
            rbStats.Text = prog + "   |   every ping failed";
            rbVerdict.Text = "Nothing came back. The server may block ping (many game servers do) - try 1.1.1.1 instead.";
            return;
        }
        List<double> so = new List<double>(ok); so.Sort();
        double med = so[so.Count / 2], p95 = so[(int)(so.Count * 0.95)], max = so[so.Count - 1];
        foreach (double v in ok) if (v > med + 80 && v > med * 1.5) spikes++;
        double perMin = Math.Max(secsDone / 60, 0.25);
        rbStats.Text = prog + "   |   ping " + Math.Round(med) + " ms (worst 5%: " + Math.Round(p95) + ", max " + Math.Round(max) + ")   |   jitter " + Math.Round(jit) +
                       " ms   |   loss " + lossPct.ToString("0.0", CultureInfo.InvariantCulture) + "%   |   loss bursts " + bursts + "   |   lag spikes " + spikes;

        List<string> why = new List<string>();
        if (bursts / perMin >= 1 || lossPct >= 2) why.Add("Packet loss in bursts - this is the #1 cause of rubber-banding. On Wi-Fi: use a cable. On a cable: restart the modem, then call your internet provider with these numbers.");
        if (spikes / perMin >= 3 || p95 > med + 100) why.Add("Lag spikes - usually bufferbloat (something uploading) or Wi-Fi interference. Pause cloud backups/uploads and turn on SQM / Smart Queue in your router.");
        if (jit > 30) why.Add("High jitter - your inputs arrive unevenly, so the server drops some. A cable fixes most jitter.");
        if (med > 120) why.Add("High base ping - pick a closer server region and turn off any VPN.");
        if (why.Count == 0)
            why.Add(secsDone < 30 ? "Looking clean so far - let it run while you play." :
                    "Your connection looks steady. If you still rubber-band, it's likely the game's servers or your PC (frame drops). Check if others report it, and cap your FPS.");
        rbVerdict.Text = string.Join("\r\n", why.ToArray());
        rbVerdict.ForeColor = why[0].StartsWith("Packet") || why[0].StartsWith("Lag") || why[0].StartsWith("High") ? RedC : Ink;
    }

    void PaintRB(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = rbGraph.ClientSize.Width, h = rbGraph.ClientSize.Height;
        float L = 48 * S, B = 24 * S, T = 12 * S, iw = w - L - 10 * S, ih = h - B - T;
        if (iw < 50 || ih < 40) return;
        List<double> all;
        lock (rb.Lk) all = new List<double>(rb.Rtt);
        bool have = rb.Running || all.Count > 0;
        int di = Math.Max(0, Math.Min(4, rbDur.SelectedIndex));
        int[] dsecs = { 60, 120, 300, 600, 600 };
        int interval = have ? rb.IntervalMs : (di == 4 ? 1000 : 250);
        int total = have ? rb.Window : dsecs[di] * 1000 / interval;
        List<double> ok = new List<double>(); foreach (double v in all) if (v >= 0) ok.Add(v);
        ok.Sort();
        double ym = ok.Count > 0 ? Math.Max(100, ok[(int)(ok.Count * 0.99)] * 1.2) : 100;
        ym = Math.Min(1000, Math.Ceiling(ym / 50) * 50);

        using (Font f = new Font("Segoe UI", 8.5f))
        using (SolidBrush grey = new SolidBrush(Grey))
        using (Pen grid = new Pen(LineC))
        {
            StringFormat right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
            for (int i = 0; i <= 4; i++)
            {
                float y = T + ih - ih * i / 4f;
                g.DrawLine(grid, L, y, L + iw, y);
                g.DrawString(Math.Round(ym * i / 4) + "", f, grey, L - 6 * S, y, right);
            }
            g.DrawString("ms", f, grey, 4, T);
            int secs = total * interval / 1000;
            StringFormat c = new StringFormat { Alignment = StringAlignment.Center };
            int stepS = secs <= 60 ? 10 : secs <= 120 ? 20 : secs <= 300 ? 60 : 120;
            for (int sx = 0; sx <= secs; sx += stepS) g.DrawString(sx + "s", f, grey, L + iw * sx / secs, T + ih + 4 * S, c);
        }
        if (all.Count == 0)
        {
            using (Font f = new Font("Segoe UI", 12f)) using (SolidBrush b = new SolidBrush(Grey))
                g.DrawString("Press Start check on the right.", f, b, L + 20 * S, T + ih / 2 - 10 * S);
            return;
        }
        float bw = Math.Max(1f, iw / total - 0.5f);
        double med = ok.Count > 0 ? ok[ok.Count / 2] : 0;
        using (SolidBrush okB = new SolidBrush(Color.FromArgb(200, 200, 200)))
        using (SolidBrush spike = new SolidBrush(Color.FromArgb(255, 200, 60)))
        using (SolidBrush lostB = new SolidBrush(RedC))
        {
            for (int i = 0; i < all.Count; i++)
            {
                float x = L + iw * i / total;
                double v = all[i];
                if (v < 0) { g.FillRectangle(lostB, x, T, bw, ih); continue; }
                float bh = (float)(Math.Min(v, ym) / ym) * ih;
                g.FillRectangle(v > med + 80 && v > med * 1.5 ? spike : okB, x, T + ih - bh, bw, Math.Max(1, bh));
            }
        }
        using (Font f = new Font("Segoe UI", 9f, FontStyle.Bold))
        {
            float ly = T + 2;
            using (SolidBrush b = new SolidBrush(Color.FromArgb(200, 200, 200))) g.DrawString("normal", f, b, L + iw - 210 * S, ly);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(255, 200, 60))) g.DrawString("lag spike", f, b, L + iw - 150 * S, ly);
            using (SolidBrush b = new SolidBrush(RedC)) g.DrawString("lost", f, b, L + iw - 70 * S, ly);
        }
    }

    double liveNA, liveFA, liveGain, liveN95, liveF95, liveZero; bool liveOk; // last 10 s, for the live data panel
    void UpdateStats() { lock (simLock) UpdateStatsNow(); }
    void UpdateStatsNow()
    {
        List<double> n = new List<double>(), f = new List<double>();
        foreach (Sample s in sim.Samples) if (s.T > sim.T - 10000) { n.Add(s.N); f.Add(s.F); }
        if (n.Count < 10) return;
        n.Sort(); f.Sort();
        double na = Avg(n), fa = Avg(f), g = Math.Max(0, 1 - fa / na);
        int z = 0; foreach (double x in f) if (Math.Round(x) == 0) z++;
        liveNA = na; liveFA = fa; liveGain = g; liveN95 = n[(int)(n.Count * 0.95)]; liveF95 = f[(int)(f.Count * 0.95)]; liveZero = 100.0 * z / f.Count; liveOk = true;
        nAvg.Text = Math.Round(na) + " ms"; nP95.Text = "worst 5%: " + Math.Round(n[(int)(n.Count * 0.95)]) + " ms";
        fAvg.Text = Math.Round(fa) + " ms"; fP95.Text = "worst 5%: " + Math.Round(f[(int)(f.Count * 0.95)]) + " ms";
        gain.Text = Math.Round(g * 100) + "%";
        if (jumboInfo != null)
            jumboInfo.Text = SenderInfo();
        if (driftNow != null) driftNow.Text = sim.DriftMode == 0 ? "" : "Random drift right now: " + sim.CurDrift.ToString("+0;-0;0", CultureInfo.InvariantCulture) + " ms/s (new value " + Sim.DriftModeNames[sim.DriftMode].ToLower() + ")";
        if (predInfo != null)
        {
            if (!sim.Pred) predInfo.Text = "Prediction is off.";
            else if (sim.Err[0] == 0) predInfo.Text = "Scoring the methods...";
            else
            {
                string[] sn = Sim.ShortNames;
                List<string> parts = new List<string>();
                for (int i = 0; i < Sim.NM; i++) parts.Add(sn[i] + " " + sim.Err[i].ToString("0.0", CultureInfo.InvariantCulture) + (i == sim.Chosen ? " ms*" : " ms"));
                predInfo.Text = (sim.ShapeOK ? "Shape match sees: " + sim.ShapeName + ", " + (sim.ShapeP / 1000).ToString("0.0#", CultureInfo.InvariantCulture) + " s cycle.\r\n" : "Shape match: no repeating cycle found.\r\n")
                    + (sim.PredMode == Sim.ADAPTIVE ? "Adaptive leans on: " + Sim.PredNames[sim.Chosen] + ".\r\n" : "") + "Recent error: " + string.Join(", ", parts.ToArray()) + "  (* = in use)";
            }
        }
        jumps.Text = "fixed: " + (sim.Jumps.Count / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " corrections/s" + (sim.Smooth ? ", smoothed" : ", visible jumps");
        bool any = sim.Sync || sim.Stale || sim.Pred || sim.Red || sim.Smooth;
        headline.Text = any ? "Fixes cut desync from " + Math.Round(na) + " ms to " + Math.Round(fa) + " ms"
                            : "No fixes on: both clients lag by the full network trip";
    }
    static double Avg(List<double> a) { double t = 0; foreach (double v in a) t += v; return t / a.Count; }

    // ---------- drawing ----------
    void PaintTrack(object sender, PaintEventArgs e) { lock (simLock) PaintTrackNow(sender, e); }
    void PaintTrackNow(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        float w = track.ClientSize.Width, h = track.ClientSize.Height;
        Sample last = sim.Samples.Count > 0 ? sim.Samples[sim.Samples.Count - 1] : null;
        // live data panel on the left; the ring is centred in the space that's left
        float left = w >= 560 * S ? DrawLivePanel(g, last) + 16 * S : 0;
        float cx = left + (w - left) / 2, cy = h / 2, R = Math.Min(w - left, h) / 2 - 30 * S;
        if (R < 30) return;

        using (Pen p = new Pen(LineC, 22 * S)) g.DrawEllipse(p, cx - R, cy - R, 2 * R, 2 * R);
        using (Pen p = new Pen(Grey, 1) { DashStyle = DashStyle.Dash }) g.DrawEllipse(p, cx - R, cy - R, 2 * R, 2 * R);

        if (sim.NvOk)
        {
            double a = Math.Min(sim.NvTh, sim.Th), b = Math.Max(sim.NvTh, sim.Th);
            float start = (float)((a - Math.PI / 2) * 180 / Math.PI), sweep = (float)Math.Min(359.9, (b - a) * 180 / Math.PI);
            if (sweep > 0.2f)
                using (Pen p = new Pen(Color.FromArgb(140, RedC), 5 * S)) g.DrawArc(p, cx - R, cy - R, 2 * R, 2 * R, start, sweep);
        }

        Func<double, PointF> pos = ang => new PointF(cx + R * (float)Math.Cos(ang - Math.PI / 2), cy + R * (float)Math.Sin(ang - Math.PI / 2));
        PointF t0 = pos(sim.Th);
        float rt = 17 * S;
        using (Pen p = new Pen(Grey, 4 * S)) g.DrawEllipse(p, t0.X - rt, t0.Y - rt, 2 * rt, 2 * rt);
        if (sim.NvOk)
        {
            PointF q = pos(sim.NvTh); float r = 9 * S;
            using (SolidBrush b = new SolidBrush(RedC)) g.FillEllipse(b, q.X - r, q.Y - r, 2 * r, 2 * r);
        }
        if (sim.Latest != null)
        {
            PointF q = pos(sim.Disp); float r = 7 * S;
            using (SolidBrush b = new SolidBrush(Ink)) g.FillEllipse(b, q.X - r, q.Y - r, 2 * r, 2 * r);
        }

        StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using (Font big = new Font("Segoe UI", Math.Max(22f, R * 0.24f), FontStyle.Bold, GraphicsUnit.Pixel))
        using (Font sm = new Font("Segoe UI", Math.Max(12f, R * 0.065f), FontStyle.Regular, GraphicsUnit.Pixel))
        using (SolidBrush ink = new SolidBrush(Ink))
        using (SolidBrush grey = new SolidBrush(Grey))
        using (SolidBrush red = new SolidBrush(RedC))
        {
            g.DrawString(last != null ? Math.Round(last.F) + " ms" : "-", big, ink, cx, cy - R * 0.08f, sf);
            g.DrawString("fixed client desync now", sm, grey, cx, cy + R * 0.13f, sf);
            if (last != null) g.DrawString("naive: " + Math.Round(last.N) + " ms", sm, red, cx, cy + R * 0.26f, sf);
        }
    }

    // the live data panel in the top-left corner of the Desync sim
    // returns the right edge of the panel
    float DrawLivePanel(Graphics g, Sample last)
    {
        CultureInfo ic = CultureInfo.InvariantCulture;
        Func<double, string> ms = x => (x < 10 ? x.ToString("0.00", ic) : x.ToString("0", ic)) + " ms";
        var rows = new List<string[]>(); // label, value, colour (r = red, g = grey, else white)
        rows.Add(new[] { "Send rate", Fmt(sim.Rate) + " Hz", sim.Rate > 8000 ? "r" : "" });
        rows.Add(new[] { "CPU (1 core)", simLoad.ToString("0", ic) + "%", simLoad > CpuWarnPct ? "r" : "" });
        rows.Add(null);
        rows.Add(new[] { "Fixed now", last != null ? ms(last.F) : "-", "" });
        rows.Add(new[] { "Fixed avg", liveOk ? ms(liveFA) : "-", "" });
        rows.Add(new[] { "Fixed worst", liveOk ? ms(liveF95) : "-", "g" });
        rows.Add(new[] { "Naive now", last != null && sim.NvOk ? ms(last.N) : "-", "r" });
        rows.Add(new[] { "Naive avg", liveOk ? ms(liveNA) : "-", "r" });
        rows.Add(new[] { "Naive worst", liveOk ? ms(liveN95) : "-", "g" });
        rows.Add(new[] { "Desync removed", liveOk ? (liveGain * 100).ToString("0", ic) + "%" : "-", "" });
        rows.Add(new[] { "At 0 ms", liveOk ? liveZero.ToString("0", ic) + "% of time" : "-", "" });
        rows.Add(null);
        rows.Add(new[] { "Latency", FmtBox("lat", sim.Lat) + " ms" + (sim.MinDelay < 0.5 ? " (min " + sim.MinDelay.ToString(ic) + ")" : ""), sim.MinDelay < 0.5 ? "r" : "g" });
        rows.Add(new[] { "Jitter", Fmt(sim.Jit) + " ms", "g" });
        rows.Add(new[] { "Packet loss", Fmt(sim.Loss) + "%", "g" });
        rows.Add(new[] { "Clock offset", Fmt(sim.Off) + " ms", "g" });
        rows.Add(new[] { "Clock drift", sim.CurDrift.ToString("0.0", ic) + " ms/s", "g" });
        rows.Add(new[] { "Prediction", !sim.Pred ? "off" : sim.PredMode == Sim.ADAPTIVE ? "Adaptive: " + Sim.ShortNames[Math.Max(0, Math.Min(Sim.NM - 1, sim.Chosen))] : Sim.ShortNames[Math.Max(0, Math.Min(Sim.NM - 1, sim.PredMode))], "g" });
        if (sim.Senders > 1) rows.Add(new[] { "Senders", sim.Senders + " of 4", "g" });
        if (sim.Dual) rows.Add(new[] { "Jumbo lost", sim.JumboSent > 0 ? (100.0 * sim.JumboLost / sim.JumboSent).ToString("0", ic) + "%" : "-", "g" });

        using (Font hf = new Font("Segoe UI", 10f, FontStyle.Bold))
        using (Font f = new Font("Segoe UI", 9f))
        using (Font fb = new Font("Segoe UI", 9f, FontStyle.Bold))
        using (SolidBrush ink = new SolidBrush(Ink)) using (SolidBrush grey = new SolidBrush(Grey)) using (SolidBrush red = new SolidBrush(RedC))
        using (SolidBrush bg = new SolidBrush(Color.FromArgb(230, 20, 20, 20))) using (Pen border = new Pen(LineC, 1))
        {
            float lh = f.GetHeight(g) + 3 * S, pad = 10 * S;
            float colW = 0, valW = 0;
            foreach (var r in rows) if (r != null) { colW = Math.Max(colW, g.MeasureString(r[0], f).Width); valW = Math.Max(valW, g.MeasureString(r[1], fb).Width); }
            float boxW = (float)Math.Ceiling(pad * 2 + colW + 14 * S + valW);
            float boxH = pad * 2 + hf.GetHeight(g) + 6 * S;
            foreach (var r in rows) boxH += r == null ? 6 * S : lh;
            float x0 = 10 * S, y0 = 10 * S;
            g.FillRectangle(bg, x0, y0, boxW, boxH);
            g.DrawRectangle(border, x0, y0, boxW, boxH);
            float y = y0 + pad;
            g.DrawString("LIVE DATA", hf, ink, x0 + pad, y);
            y += hf.GetHeight(g) + 6 * S;
            StringFormat right = new StringFormat { Alignment = StringAlignment.Far, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            foreach (var r in rows)
            {
                if (r == null) { using (Pen p = new Pen(LineC)) g.DrawLine(p, x0 + pad, y + 3 * S, x0 + boxW - pad, y + 3 * S); y += 6 * S; continue; }
                g.DrawString(r[0], f, grey, x0 + pad, y);
                g.DrawString(r[1], fb, r[2] == "r" ? red : r[2] == "g" ? grey : ink, new RectangleF(x0 + pad + colW, y, boxW - 2 * pad - colW, lh), right);
                y += lh;
            }
            return x0 + boxW;
        }
    }

    void PaintChart(object sender, PaintEventArgs e) { lock (simLock) PaintChartNow(sender, e); }
    void PaintChartNow(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = chart.ClientSize.Width, h = chart.ClientSize.Height;
        float L = 44 * S, B = 22 * S, T = 10 * S, iw = w - L - 8 * S, ih = h - B - T;
        if (iw < 50 || ih < 30) return;

        List<double> v = new List<double>();
        foreach (Sample s in sim.Samples) v.Add(s.N);
        v.Sort();
        double ym = 50;
        if (v.Count > 0) ym = Math.Max(50, v[(int)(v.Count * 0.98)]);
        ym = Math.Ceiling(ym / 50) * 50;

        using (Font f = new Font("Segoe UI", 8.5f))
        using (SolidBrush grey = new SolidBrush(Grey))
        using (Pen grid = new Pen(LineC))
        {
            StringFormat right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
            StringFormat center = new StringFormat { Alignment = StringAlignment.Center };
            for (int i = 0; i <= 4; i++)
            {
                float y = T + ih - ih * i / 4f;
                g.DrawLine(grid, L, y, L + iw, y);
                g.DrawString(Math.Round(ym * i / 4).ToString(), f, grey, L - 6 * S, y, right);
            }
            StringFormat farTop = new StringFormat { Alignment = StringAlignment.Far };
            for (int s = 0; s <= 15; s += 5)
                g.DrawString(s == 0 ? "now" : "-" + s + "s", f, grey, L + iw - iw * s / 15f, T + ih + 4 * S, s == 0 ? farTop : center);
        }

        if (sim.Samples.Count < 2) return;
        PointF[] pn = new PointF[sim.Samples.Count], pf = new PointF[sim.Samples.Count];
        for (int i = 0; i < sim.Samples.Count; i++)
        {
            Sample s = sim.Samples[i];
            float x = L + iw - (float)((sim.T - s.T) / 15000) * iw;
            pn[i] = new PointF(x, T + ih - (float)(Math.Min(s.N, ym) / ym) * ih);
            pf[i] = new PointF(x, T + ih - (float)(Math.Min(s.F, ym) / ym) * ih);
        }
        try
        {
            using (Pen p = new Pen(RedC, 1.5f * S)) g.DrawLines(p, Finite(pn));
            using (Pen p = new Pen(Ink, 2f * S)) g.DrawLines(p, Finite(pf));
        }
        catch { } // a bad point must never crash the app
    }
    static PointF[] Finite(PointF[] pts)
    {
        List<PointF> o = new List<PointF>();
        foreach (PointF q in pts) if (!float.IsNaN(q.X) && !float.IsNaN(q.Y) && !float.IsInfinity(q.X) && !float.IsInfinity(q.Y)) o.Add(q);
        if (o.Count < 2) { o.Clear(); o.Add(PointF.Empty); o.Add(PointF.Empty); }
        return o.ToArray();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (cpuWarn != null && cpuWarn.Visible) cpuWarn.Location = new Point((ClientSize.Width - cpuWarn.Width) / 2, (ClientSize.Height - cpuWarn.Height) / 2);
    }

    protected override void SetVisibleCore(bool value)
    {
        if (!allowShow) { value = false; if (!IsHandleCreated) CreateHandle(); }
        base.SetVisibleCore(value);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        SaveSettings();
        if (!reallyExit && setCloseToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!trayHintShown)
            {
                trayHintShown = true;
                try { tray.ShowBalloonTip(4000, "Desync Killer is still running", "It's in the system tray. Right-click the icon to open it or exit.", ToolTipIcon.Info); } catch { }
            }
            return;
        }
        rb.Running = false; stopSim = true;
        if (gmOn || gmBusy) { try { GameOff(); } catch { } } // always put everything back
        if (tray != null) { tray.Visible = false; tray.Dispose(); }
        base.OnFormClosing(e);
    }

    // ---------- system tray ----------
    void CreateTray()
    {
        trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("Open Desync Killer", null, (s, e) => ShowFromTray());
        trayRbItem = new ToolStripMenuItem("Start connection check", null, (s, e) => { if (rb.Running) ToggleRB(); else StartRB(rbHost.Text.Trim(), 4); });
        trayMenu.Items.Add(trayRbItem);
        ToolStripMenuItem trayGm = new ToolStripMenuItem("Turn on Game mode", null, (s, e) => ToggleGame());
        trayMenu.Items.Add(trayGm);
        trayMenu.Items.Add("Open saved logs", null, (s, e) => OpenDataDir());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Exit", null, (s, e) => { reallyExit = true; Close(); });
        trayMenu.Opening += (s, e) => { trayRbItem.Text = rb.Running ? "Stop connection check" : "Start connection check (until stopped)"; trayGm.Text = gmOn ? "Turn off Game mode" : gmBusy ? "Cancel Game mode" : "Turn on Game mode"; };
        tray = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, Text = "Desync Killer", ContextMenuStrip = trayMenu, Visible = true };
        tray.DoubleClick += (s, e) => ShowFromTray();
    }

    void ShowFromTray()
    {
        allowShow = true;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        lastMs = sw.Elapsed.TotalMilliseconds;
    }

    void UpdateTray()
    {
        if (tray == null) return;
        string t = "Desync Killer";
        if (rb.Running)
        {
            double r = rb.LastRtt;
            t = "Desync Killer: " + (r < 0 ? "ping lost" : "ping " + Math.Round(r) + " ms") + ", " + rb.Bursts + " loss bursts";
        }
        if (t.Length > 63) t = t.Substring(0, 63);
        try { tray.Text = t; } catch { }
        int ev = rb.BurstEvents;
        if (ev != lastBurstSeen)
        {
            lastBurstSeen = ev;
            if (setNotify && rb.Running && (DateTime.Now - lastAlert).TotalSeconds > 120)
            {
                lastAlert = DateTime.Now;
                try { tray.ShowBalloonTip(6000, "Packet loss burst", "Your connection to " + rb.Host + " just dropped several packets in a row. This is when rubber-banding happens.", ToolTipIcon.Warning); } catch { }
            }
        }
    }

    // ---------- start with Windows ----------
    static bool IsStartupOn()
    {
        try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("DesyncKiller") != null; }
        catch { return false; }
    }

    void SetStartup(bool on)
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("DesyncKiller", "\"" + Application.ExecutablePath + "\" --background");
                else k.DeleteValue("DesyncKiller", false);
            }
        }
        catch (Exception ex) { MessageBox.Show(this, "Couldn't change the startup setting: " + ex.Message, "Desync Killer"); }
    }

    // ---------- settings tab ----------
    // ---------- DNS changer: one DNS server at a time, for the whole PC ----------
    class DnsChoice { public string Name, V4, V6, Note; public RadioButton Rb; public Label Speed; }
    readonly List<DnsChoice> dnsChoices = new List<DnsChoice>();
    Label dnsNow, dnsStatus; TextBox dnsCustom; Button dnsApply, dnsTest;

    // the network adapters in use: up, not loopback or tunnel, with a gateway
    static List<NetworkInterface> ActiveAdapters()
    {
        List<NetworkInterface> o = new List<NetworkInterface>();
        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                bool gw = false;
                foreach (GatewayIPAddressInformation g in ni.GetIPProperties().GatewayAddresses) if (!g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any)) gw = true;
                if (gw) o.Add(ni);
            }
        }
        catch { }
        return o;
    }

    void RefreshDnsNow()
    {
        List<NetworkInterface> ads = ActiveAdapters();
        if (ads.Count == 0) { dnsNow.Text = "No active network found. Connect to Wi-Fi or Ethernet first."; return; }
        List<string> parts = new List<string>();
        foreach (NetworkInterface ni in ads)
        {
            List<string> d = new List<string>();
            try { foreach (IPAddress a in ni.GetIPProperties().DnsAddresses) d.Add(a.ToString()); } catch { }
            parts.Add(ni.Name + " (" + ni.Description + ")  -  DNS now: " + (d.Count > 0 ? string.Join(", ", d.ToArray()) : "none"));
        }
        dnsNow.Text = string.Join("\r\n", parts.ToArray());
    }

    // time one DNS lookup (a standard question for www.roblox.com over UDP), in ms; -1 if no answer
    public static double DnsQueryMs(IPAddress server, int port, string host, int timeoutMs)
    {
        try
        {
            List<byte> q = new List<byte>();
            ushort id = (ushort)new Random().Next(1, 65535);
            q.Add((byte)(id >> 8)); q.Add((byte)id); q.Add(0x01); q.Add(0x00); q.Add(0); q.Add(1); q.Add(0); q.Add(0); q.Add(0); q.Add(0); q.Add(0); q.Add(0);
            foreach (string label in host.Split('.')) { q.Add((byte)label.Length); q.AddRange(Encoding.ASCII.GetBytes(label)); }
            q.Add(0); q.Add(0); q.Add(1); q.Add(0); q.Add(1);
            using (UdpClient u = new UdpClient(server.AddressFamily))
            {
                u.Client.ReceiveTimeout = timeoutMs;
                Stopwatch w = Stopwatch.StartNew();
                u.Send(q.ToArray(), q.Count, new IPEndPoint(server, port));
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                while (w.ElapsedMilliseconds < timeoutMs)
                {
                    byte[] r = u.Receive(ref from);
                    if (r.Length >= 12 && r[0] == (byte)(id >> 8) && r[1] == (byte)id && (r[2] & 0x80) != 0) return w.Elapsed.TotalMilliseconds;
                }
            }
        }
        catch { }
        return -1;
    }

    void TestDnsSpeed()
    {
        dnsTest.Enabled = false; dnsStatus.Text = "Testing... each server gets 5 lookups.";
        List<KeyValuePair<DnsChoice, IPAddress>> jobs = new List<KeyValuePair<DnsChoice, IPAddress>>();
        foreach (DnsChoice c in dnsChoices)
        {
            string addr = c.Name == "Custom" ? dnsCustom.Text.Trim() : c.V4;
            IPAddress ip;
            if (addr != null && IPAddress.TryParse(addr, out ip)) { jobs.Add(new KeyValuePair<DnsChoice, IPAddress>(c, ip)); c.Speed.Text = "testing..."; }
            else if (c.Name != "Automatic") c.Speed.Text = "";
        }
        // Automatic: test the DNS the PC uses now
        foreach (NetworkInterface ni in ActiveAdapters())
        {
            try { foreach (IPAddress a in ni.GetIPProperties().DnsAddresses) if (a.AddressFamily == AddressFamily.InterNetwork) { jobs.Insert(0, new KeyValuePair<DnsChoice, IPAddress>(dnsChoices[0], a)); dnsChoices[0].Speed.Text = "testing..."; goto found; } } catch { }
        }
        found:
        Thread th = new Thread(() =>
        {
            Dictionary<DnsChoice, double> res = new Dictionary<DnsChoice, double>();
            foreach (KeyValuePair<DnsChoice, IPAddress> j in jobs)
            {
                if (res.ContainsKey(j.Key)) continue;
                List<double> t = new List<double>();
                for (int i = 0; i < 5; i++) { double ms = DnsQueryMs(j.Value, 53, i % 2 == 0 ? "www.roblox.com" : "www.google.com", 1000); if (ms >= 0) t.Add(ms); }
                t.Sort();
                res[j.Key] = t.Count >= 2 ? t[t.Count / 2] : -1;
                DnsChoice ch = j.Key; double v = res[ch];
                try { BeginInvoke((Action)(() => ch.Speed.Text = v < 0 ? "no answer" : Math.Round(v) + " ms")); } catch { }
            }
            try
            {
                BeginInvoke((Action)(() =>
                {
                    dnsTest.Enabled = true;
                    DnsChoice best = null;
                    foreach (KeyValuePair<DnsChoice, double> kv in res) if (kv.Value >= 0 && (best == null || kv.Value < res[best])) best = kv.Key;
                    foreach (DnsChoice c in dnsChoices) c.Speed.ForeColor = c == best ? RedC : Grey;
                    dnsStatus.Text = best == null ? "No server answered. Your network may block outside DNS." : "Fastest here: " + best.Name + " (" + Math.Round(res[best]) + " ms). Lower is better.";
                }));
            }
            catch { }
        });
        th.IsBackground = true; th.Start();
    }

    // the Windows commands that set one DNS server (or Automatic) on each adapter, then clear the DNS cache
    public static List<string> DnsCommands(List<string> adapters, bool automatic, string v4, string v6)
    {
        List<string> cmds = new List<string>();
        foreach (string a in adapters)
        {
            string n = a.Replace("\"", "");
            if (automatic)
            {
                cmds.Add("netsh interface ipv4 set dnsservers name=\"" + n + "\" source=dhcp");
                cmds.Add("netsh interface ipv6 set dnsservers name=\"" + n + "\" source=dhcp");
                continue;
            }
            cmds.Add(v4 != null ? "netsh interface ipv4 set dnsservers name=\"" + n + "\" source=static address=" + v4 + " register=primary validate=no"
                                : "netsh interface ipv4 set dnsservers name=\"" + n + "\" source=dhcp");
            cmds.Add(v6 != null ? "netsh interface ipv6 set dnsservers name=\"" + n + "\" source=static address=" + v6 + " register=primary validate=no"
                                : "netsh interface ipv6 set dnsservers name=\"" + n + "\" source=dhcp");
        }
        cmds.Add("ipconfig /flushdns");
        return cmds;
    }

    void ApplyDns()
    {
        DnsChoice c = null;
        foreach (DnsChoice d in dnsChoices) if (d.Rb.Checked) c = d;
        if (c == null) { dnsStatus.Text = "Pick one DNS first."; return; }
        List<NetworkInterface> ads = ActiveAdapters();
        if (ads.Count == 0) { dnsStatus.Text = "No active network found."; return; }
        string v4 = c.V4, v6 = c.V6;
        if (c.Name == "Custom")
        {
            IPAddress ip;
            if (!IPAddress.TryParse(dnsCustom.Text.Trim(), out ip)) { dnsStatus.Text = "That custom address isn't valid. Example: 1.0.0.1"; return; }
            if (ip.AddressFamily == AddressFamily.InterNetworkV6) { v4 = null; v6 = ip.ToString(); } else { v4 = ip.ToString(); v6 = null; }
        }
        List<string> names = new List<string>(); foreach (NetworkInterface ni in ads) names.Add(ni.Name);
        List<string> cmds = DnsCommands(names, c.Name == "Automatic", v4, v6);
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c " + string.Join(" & ", cmds.ToArray())) { Verb = "runas", UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden };
            using (Process pr = Process.Start(psi)) { pr.WaitForExit(15000); }
            RefreshDnsNow();
            dnsStatus.Text = c.Name == "Automatic" ? "Back to Automatic: your router or internet provider's DNS." : "Done: every app now uses " + c.Name + (c.Name == "Custom" ? " (" + (v4 ?? v6) + ")" : "") + ". The DNS cache was cleared too.";
            SaveSettings();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            dnsStatus.Text = ex.NativeErrorCode == 1223 ? "Not changed: Windows needs admin permission to change DNS, and the request was declined." : "Couldn't change DNS: " + ex.Message;
        }
        catch (Exception ex) { dnsStatus.Text = "Couldn't change DNS: " + ex.Message; }
    }

    Control BuildViewDns()
    {
        FlowLayoutPanel v = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(Px(4), Px(12), 0, Px(16)) };
        int W = Px(720);
        v.Controls.Add(new Label { Text = "DNS changer", Font = new Font("Segoe UI", 24f, FontStyle.Bold), AutoSize = true });
        v.Controls.Add(new Label { Text = "Picks the one DNS server your whole PC uses, for every app. DNS turns names like roblox.com into addresses. It can make websites and game logins start a little faster, but it does not change ping, lag or rubber-banding inside a match.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(Px(2), Px(4), 0, Px(10)) });
        dnsNow = new Label { AutoSize = true, MaximumSize = new Size(W, 0), Font = new Font("Segoe UI", 10f, FontStyle.Bold), Margin = new Padding(Px(2), 0, 0, Px(4)) };
        v.Controls.Add(dnsNow);
        Button refresh = Btn("Refresh"); refresh.FlatAppearance.BorderSize = 1; refresh.Click += (s, e) => RefreshDnsNow();
        v.Controls.Add(refresh);

        v.Controls.Add(new Label { Text = "Choose one", Font = new Font("Segoe UI", 14f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, Px(14), 0, Px(4)) });
        string[,] presets = {
            { "Automatic", "", "", "Your router or internet provider (the Windows default)" },
            { "Cloudflare", "1.1.1.1", "2606:4700:4700::1111", "Fast, privacy-focused" },
            { "Google", "8.8.8.8", "2001:4860:4860::8888", "Fast and reliable" },
            { "Quad9", "9.9.9.9", "2620:fe::fe", "Blocks known malicious sites" },
            { "OpenDNS", "208.67.222.222", "2620:119:35::35", "By Cisco, optional filtering" },
            { "Custom", "", "", "Any DNS address you type" } };
        Panel group = new Panel { Width = W, Height = Px(44) * 6 + Px(6), Margin = new Padding(0) };
        for (int i = 0; i < 6; i++)
        {
            DnsChoice c = new DnsChoice { Name = presets[i, 0], V4 = presets[i, 1].Length > 0 ? presets[i, 1] : null, V6 = presets[i, 2].Length > 0 ? presets[i, 2] : null, Note = presets[i, 3] };
            int y = Px(44) * i;
            c.Rb = new RadioButton { Text = c.Name + (c.V4 != null ? "   " + c.V4 : ""), Font = new Font("Segoe UI", 11f, FontStyle.Bold), AutoSize = true, Location = new Point(0, y + Px(4)), Cursor = Cursors.Hand, Checked = i == 0 };
            group.Controls.Add(c.Rb);
            if (c.Name == "Custom")
            {
                dnsCustom = new TextBox { Width = Px(200), Location = new Point(Px(120), y + Px(4)), Font = new Font("Segoe UI", 10.5f), BackColor = Field, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle };
                DnsChoice cc = c; dnsCustom.Enter += (s, e) => cc.Rb.Checked = true;
                group.Controls.Add(dnsCustom);
            }
            group.Controls.Add(new Label { Text = c.Note, ForeColor = Grey, AutoSize = true, Location = new Point(Px(340), y + Px(8)) });
            c.Speed = new Label { Text = "", ForeColor = Grey, AutoSize = false, Width = Px(90), TextAlign = ContentAlignment.MiddleRight, Location = new Point(W - Px(100), y + Px(6)), Font = new Font("Segoe UI", 10f, FontStyle.Bold) };
            group.Controls.Add(c.Speed);
            dnsChoices.Add(c);
        }
        v.Controls.Add(group);

        FlowLayoutPanel row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, Px(8), 0, 0) };
        dnsTest = Btn("Test speed"); dnsTest.FlatAppearance.BorderSize = 1; dnsTest.Click += (s, e) => TestDnsSpeed();
        dnsApply = Btn("Apply to all apps"); dnsApply.BackColor = RedC; dnsApply.ForeColor = Color.White; dnsApply.FlatAppearance.BorderColor = RedC;
        dnsApply.Click += (s, e) => ApplyDns();
        row.Controls.Add(dnsTest); row.Controls.Add(dnsApply);
        v.Controls.Add(row);
        dnsStatus = new Label { AutoSize = true, MaximumSize = new Size(W, 0), Font = new Font("Segoe UI", 10.5f), Margin = new Padding(Px(2), Px(8), 0, 0) };
        v.Controls.Add(dnsStatus);
        v.Controls.Add(new Label { Text = "Windows asks for admin permission each time you apply, because DNS is a system setting. Only one server is set, with no backup: if it ever stops answering, websites and games won't connect until you switch, so pick Automatic to undo.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(Px(2), Px(14), 0, 0) });
        RefreshDnsNow();
        return v;
    }

    // ---------- Game mode tab ----------
    const int GM = 7;
    readonly WifiSteady wifi = new WifiSteady();
    bool gmOn, gmWantWifi = true, gmWantPause = true, gmRepair; volatile bool gmBusy, gmCancel; int gmRun;
    NetResult gmBefore, gmNow; string gmWifiText = "", gmPauseErr;
    Button gmBtn, gmTest, gmFair, gmLoadBtn; Label gmLoadText; Label[,] gmLoadCells; volatile bool gmLoading, gmLoadEnd; Label gmAdvice; Label gmState, gmVerdict, gmWifiLbl, gmPauseLbl, gmSpeed, gmAppInfo; CheckBox gmWifiBox, gmPauseBox;
    DBPanel gmChart; Label[,] gmCells; TableLayoutPanel gmApps;
    long gmRx = -1, gmTx; double gmSpeedAt; volatile bool gmSpeedBusy;

    static string F0(double v) { return v.ToString(v < 10 ? "0.0" : "0", CultureInfo.InvariantCulture); }

    Control BuildViewGame()
    {
        FlowLayoutPanel v = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(Px(4), Px(8), 0, Px(16)) };
        v.HandleCreated += (s, e) => { try { SetWindowTheme(v.Handle, "DarkMode_Explorer", null); } catch { } };
        int W = Px(800);
        v.Controls.Add(new Label { Text = "Game mode", Font = new Font("Segoe UI", 24f, FontStyle.Bold), AutoSize = true });
        v.Controls.Add(new Label { Text = "Fixes the lag your own PC and Wi-Fi cause, and tests your real connection before and after to show if it helped. It can't fix the game's server or other players' lag.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(Px(2), Px(2), 0, Px(10)) });

        FlowLayoutPanel row = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0) };
        gmBtn = Btn("Turn on Game mode"); gmBtn.Font = new Font("Segoe UI", 12f, FontStyle.Bold); gmBtn.Padding = new Padding(Px(10), Px(4), Px(10), Px(4)); gmBtn.Click += (s, e) => ToggleGame();
        gmTest = Btn("Test only"); gmTest.FlatAppearance.BorderSize = 1; gmTest.Padding = new Padding(Px(8), Px(5), Px(8), Px(5)); gmTest.Click += (s, e) => { if (!gmBusy) RunGame(false); };
        gmFair = Btn("Fair Wi-Fi test (80 s)"); gmFair.FlatAppearance.BorderSize = 1; gmFair.Padding = new Padding(Px(8), Px(5), Px(8), Px(5)); gmFair.Visible = false; gmFair.Click += (s, e) => { if (!gmBusy) RunFair(); };
        row.Controls.Add(gmBtn); row.Controls.Add(gmTest); row.Controls.Add(gmFair); v.Controls.Add(row);
        gmState = new Label { AutoSize = true, MaximumSize = new Size(W, 0), Font = new Font("Segoe UI", 10.5f), Margin = new Padding(Px(2), Px(4), 0, Px(6)), Text = "Off. Takes about 35 seconds to turn on, because it tests your connection twice." };
        v.Controls.Add(gmState);

        gmWifiBox = new CheckBox { Text = "Steady Wi-Fi: stop scanning and power saving", AutoSize = true, Checked = gmWantWifi, Cursor = Cursors.Hand, Margin = new Padding(Px(4), Px(4), 0, 0) };
        gmWifiLbl = new Label { ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W - Px(24), 0), Margin = new Padding(Px(22), 0, 0, Px(4)) };
        gmPauseBox = new CheckBox { Text = "Pause Windows Update and Store downloads", AutoSize = true, Checked = gmWantPause, Cursor = Cursors.Hand, Margin = new Padding(Px(4), Px(4), 0, 0) };
        gmPauseLbl = new Label { ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W - Px(24), 0), Margin = new Padding(Px(22), 0, 0, Px(4)) };
        gmWifiBox.CheckedChanged += (s, e) => { gmWantWifi = gmWifiBox.Checked; SaveSettings(); };
        gmPauseBox.CheckedChanged += (s, e) => { gmWantPause = gmPauseBox.Checked; SaveSettings(); };
        v.Controls.Add(gmWifiBox); v.Controls.Add(gmWifiLbl); v.Controls.Add(gmPauseBox); v.Controls.Add(gmPauseLbl);

        v.Controls.Add(new Label { Text = "Did it help?", Font = new Font("Segoe UI", 14f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, Px(14), 0, Px(4)) });
        gmVerdict = new Label { AutoSize = true, MaximumSize = new Size(W, 0), Font = new Font("Segoe UI", 11f, FontStyle.Bold), Margin = new Padding(Px(2), 0, 0, Px(8)), Text = "No test yet." };
        v.Controls.Add(gmVerdict);
        gmAdvice = new Label { AutoSize = true, MaximumSize = new Size(W, 0), ForeColor = Grey, Margin = new Padding(Px(2), 0, 0, Px(8)) };
        v.Controls.Add(gmAdvice);
        TableLayoutPanel tb = new TableLayoutPanel { ColumnCount = 3, RowCount = 6, Width = W, Height = Px(28) * 6, Margin = new Padding(0) };
        tb.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56)); tb.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22)); tb.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22));
        string[] rn = { "", "Usual ping", "Jitter (change from packet to packet)", "Late packets (over 10 ms slower, or lost)", "Lost packets", "Ping to your own router" };
        gmCells = new Label[6, 2];
        for (int r = 0; r < 6; r++)
        {
            tb.RowStyles.Add(new RowStyle(SizeType.Absolute, Px(28)));
            tb.Controls.Add(new Label { Text = rn[r], ForeColor = Grey, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0) }, 0, r);
            for (int c = 0; c < 2; c++) { gmCells[r, c] = new Label { Text = r == 0 ? (c == 0 ? "Before" : "Now") : "-", ForeColor = r == 0 ? Grey : Ink, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, Margin = new Padding(0) }; tb.Controls.Add(gmCells[r, c], c + 1, r); }
        }
        v.Controls.Add(tb);
        gmChart = new DBPanel { Width = W, Height = Px(130), BackColor = BG, Margin = new Padding(0, Px(8), 0, 0) };
        gmChart.Paint += PaintGame; v.Controls.Add(gmChart);

        v.Controls.Add(new Label { Text = "Lag under load (bufferbloat)", Font = new Font("Segoe UI", 14f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, Px(18), 0, Px(2)) });
        v.Controls.Add(new Label { Text = "Shows how much your ping jumps when your internet is full, like when someone downloads a game. It opens speedtest.net in your browser to fill your internet, and measures your real ping while that runs.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(Px(2), 0, 0, Px(6)) });
        gmLoadBtn = Btn("Start load test"); gmLoadBtn.FlatAppearance.BorderSize = 1; gmLoadBtn.Click += (s, e) => { if (gmLoading) gmLoadEnd = true; else if (!gmBusy) RunLoad(); }; v.Controls.Add(gmLoadBtn);
        gmLoadText = new Label { AutoSize = true, MaximumSize = new Size(W, 0), Font = new Font("Segoe UI", 11f, FontStyle.Bold), Margin = new Padding(Px(2), Px(4), 0, Px(6)), Text = "No test yet." };
        v.Controls.Add(gmLoadText);
        TableLayoutPanel lt = new TableLayoutPanel { ColumnCount = 4, RowCount = 6, Width = W, Height = Px(28) * 6, Margin = new Padding(0) };
        lt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40)); for (int c = 0; c < 3; c++) lt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20));
        string[] ln = { "", "Usual ping", "Slowest 5% of pings", "Lost packets", "Ping to your own router", "Speed" }, lc = { "Quiet", "Downloading", "Uploading" };
        gmLoadCells = new Label[6, 3];
        for (int r = 0; r < 6; r++)
        {
            lt.RowStyles.Add(new RowStyle(SizeType.Absolute, Px(28)));
            lt.Controls.Add(new Label { Text = ln[r], ForeColor = Grey, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0) }, 0, r);
            for (int c = 0; c < 3; c++) { gmLoadCells[r, c] = new Label { Text = r == 0 ? lc[c] : "-", ForeColor = r == 0 ? Grey : Ink, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight, Margin = new Padding(0) }; lt.Controls.Add(gmLoadCells[r, c], c + 1, r); }
        }
        v.Controls.Add(lt);

        v.Controls.Add(new Label { Text = "Apps using the internet", Font = new Font("Segoe UI", 14f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, Px(18), 0, Px(2)) });
        gmSpeed = new Label { AutoSize = true, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), Margin = new Padding(Px(2), 0, 0, Px(2)), Text = "Your whole PC right now: measuring..." };
        v.Controls.Add(gmSpeed);
        v.Controls.Add(new Label { Text = "If that's more than a few Mbps before you play, something is downloading or uploading. Close it here, then press Test again. To see the speed of each app, open Task Manager and sort by Network.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(Px(2), 0, 0, Px(6)) });
        gmApps = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Width = W, Margin = new Padding(0) };
        gmApps.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(250))); gmApps.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(450))); gmApps.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(90)));
        v.Controls.Add(gmApps);
        gmAppInfo = new Label { ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(Px(2), Px(4), 0, Px(4)) };
        v.Controls.Add(gmAppInfo);
        Button rf = Btn("Refresh list"); rf.FlatAppearance.BorderSize = 1; rf.Click += (s, e) => RefreshApps(); v.Controls.Add(rf);
        ShowGameParts();
        return v;
    }

    void Ui(Action a) { try { if (IsHandleCreated) BeginInvoke(a); } catch { } }

    void ToggleGame()
    {
        if (gmOn || gmBusy) { GameOff(); return; }
        RunGame(true);
    }

    void GameOff()
    {
        bool was = gmOn; gmCancel = true; gmRun++; gmBusy = false; gmOn = false;
        if (gmLoading) { gmLoading = false; gmLoadText.Text = "Cancelled."; }
        wifi.TurnOff(); DownloadPause.TurnOff(); gmRepair = false; gmWifiText = ""; gmPauseErr = null; SaveSettings();
        gmState.ForeColor = Ink; gmState.Text = was ? "Off. Your Wi-Fi settings are back to how they were, and downloads can run again." : "Cancelled. Nothing was changed.";
        ShowGameParts(); ShowGameResult();
    }

    static IPAddress RouterAddress()
    {
        foreach (NetworkInterface ni in ActiveAdapters())
            foreach (GatewayIPAddressInformation g in ni.GetIPProperties().GatewayAddresses)
                if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) return g.Address;
        return null;
    }

    // turnOn: test, change the settings, test again. Otherwise just test, and compare if there's something to compare with
    void RunGame(bool turnOn)
    {
        int run = ++gmRun; gmBusy = true; gmCancel = false;
        bool first = turnOn || !gmOn; if (first) { gmBefore = gmNow = null; }
        string host = rbHost != null && rbHost.Text.Trim().Length > 0 ? rbHost.Text.Trim() : "1.1.1.1";
        bool wantWifi = gmWantWifi, wantPause = gmWantPause;
        gmState.ForeColor = Ink; ShowGameParts(); ShowGameResult();
        Func<bool> stop = () => gmCancel || run != gmRun;
        Action<string> say = t => Ui(() => { if (!stop()) gmState.Text = t; });
        Thread th = new Thread(() =>
        {
            try
            {
                IPAddress ip; if (!IPAddress.TryParse(host, out ip)) ip = Dns.GetHostAddresses(host)[0];
                IPAddress router = RouterAddress();
                string what = turnOn ? "Step 1 of 3: testing your connection as it is now" : "Testing your connection";
                NetResult a = NetResult.Measure(ip, router, 15, s => say(what + "...  " + s + " s left"), stop);
                if (stop() || a == null) return;
                if (!turnOn) { Ui(() => { if (stop()) return; if (gmOn && gmBefore != null) gmNow = a; else gmBefore = a; GameDone(host); }); return; }
                Ui(() => { if (stop()) return; gmBefore = a; ShowGameResult(); });
                say("Step 2 of 3: changing the settings." + (wantPause ? " Windows will ask for admin permission to pause downloads." : ""));
                Ui(() => // on the window's thread, so turning it off at the same moment can't get mixed up
                {
                    if (stop()) return;
                    gmOn = true; gmRepair = true; SaveSettings();
                    gmWifiText = wantWifi ? wifi.TurnOn() : "Left alone";
                    gmPauseErr = wantPause ? TryPause() : "Left alone";
                    ShowGameParts();
                    Thread t2 = new Thread(() =>
                    {
                        for (int i = 0; i < 40 && !stop(); i++) Thread.Sleep(100); // give the changes a moment to work
                        NetResult b = stop() ? null : NetResult.Measure(ip, router, 15, s => say("Step 3 of 3: testing again...  " + s + " s left"), stop);
                        if (b != null) Ui(() => { if (stop()) return; gmNow = b; GameDone(host); });
                    });
                    t2.IsBackground = true; t2.Start();
                });
            }
            catch (Exception ex) { string m = ex.Message; Ui(() => { if (stop()) return; gmBusy = false; gmState.ForeColor = RedC; gmState.Text = "Couldn't test " + host + ": " + m; ShowGameParts(); }); }
        });
        th.IsBackground = true; th.Start();
    }
    // Is Steady Wi-Fi helping here? Eight turns of 8 seconds, off and on in a balanced order, so a random burst can't decide it alone
    void RunFair()
    {
        int run = ++gmRun; gmBusy = true; gmCancel = false; string host = rbHost != null && rbHost.Text.Trim().Length > 0 ? rbHost.Text.Trim() : "1.1.1.1";
        ShowGameParts(); gmVerdict.Text = "Running the fair Wi-Fi test. Use your PC as normal...";
        Func<bool> stop = () => gmCancel || run != gmRun;
        Thread th = new Thread(() =>
        {
            List<NetResult> off = new List<NetResult>(), on = new List<NetResult>();
            try
            {
                IPAddress ip; if (!IPAddress.TryParse(host, out ip)) ip = Dns.GetHostAddresses(host)[0];
                IPAddress router = RouterAddress(); bool[] plan = { false, true, true, false, true, false, false, true };
                for (int i = 0; i < 8; i++)
                {
                    bool o = plan[i]; int n = i + 1;
                    Ui(() => { if (!stop()) wifi.Flip(o); });
                    for (int k = 0; k < 20; k++) { if (stop()) return; Thread.Sleep(100); } // let the Wi-Fi settle first
                    NetResult r = NetResult.Measure(ip, router, 8, sec => Ui(() => { if (!stop()) gmState.Text = "Turn " + n + " of 8: Steady Wi-Fi " + (o ? "on" : "off") + "...  " + sec + " s"; }), stop);
                    if (r == null) return;
                    (o ? on : off).Add(r);
                }
                Ui(() => { if (!stop()) FairDone(off, on); });
            }
            catch (Exception ex) { string m = ex.Message; Ui(() => { if (stop()) return; wifi.Flip(true); gmBusy = false; gmState.Text = "Couldn't finish the test: " + m; ShowGameParts(); ShowGameResult(); }); }
        });
        th.IsBackground = true; th.Start();
    }
    static string FairText(int c, double off, double on)
    {
        string n = " Late packets: " + F0(off) + "% with it off, " + F0(on) + "% with it on.";
        return c > 0 ? "Fair test: Steady Wi-Fi helps on this PC, so it stays on." + n
            : c < 0 ? "Fair test: Steady Wi-Fi makes it worse on this PC, so I turned it off and unticked it." + n
            : "Fair test: no clear difference, so Steady Wi-Fi isn't the cause or the cure. It stays on." + n;
    }
    void FairDone(List<NetResult> off, List<NetResult> on)
    {
        int c = NetResult.CompareTurns(off, on);
        if (c < 0) { wifi.TurnOff(); gmWifiText = "Off: the fair test showed it makes your Wi-Fi worse"; gmWantWifi = false; gmWifiBox.Checked = false; SaveSettings(); } else wifi.Flip(true);
        gmBusy = false; gmState.Text = "On. Keep Desync Killer open (the tray is fine) while you play. Turn it off when you're done.";
        ShowGameParts(); gmVerdict.Text = FairText(c, NetResult.AvgLate(off), NetResult.AvgLate(on));
    }
    void RefreshAdvice()
    {
        ThreadPool.QueueUserWorkItem(o =>
        {
            int ch = WifiSteady.Channel(); double mb = 0;
            foreach (NetworkInterface ni in ActiveAdapters()) { if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) { try { mb = ni.Speed / 1e6; } catch { } } }
            string t = WifiSteady.Advice(ch, mb); Ui(() => gmAdvice.Text = t);
        });
    }
    // total bytes in and out of the adapters in use
    static bool ReadTraffic(out long rx, out long tx)
    {
        rx = tx = 0; bool ok = false;
        try { foreach (NetworkInterface ni in ActiveAdapters()) { IPv4InterfaceStatistics st = ni.GetIPv4Statistics(); rx += st.BytesReceived; tx += st.BytesSent; ok = true; } } catch { return false; }
        return ok;
    }
    static void OpenSpeedTest() { Process.Start(new ProcessStartInfo("https://www.speedtest.net/") { UseShellExecute = true }); }

    void RunLoad()
    {
        if (MessageBox.Show(this, "This opens speedtest.net in your browser. When it does, press GO there and let it finish. The app measures your ping while it runs.\n\nA speed test fills your internet for about 30 seconds and can use several hundred MB, or more on a very fast connection. Don't run it during a match, or on a connection with a data limit.", "Desync Killer", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        int run = ++gmRun; gmBusy = gmLoading = true; gmCancel = gmLoadEnd = false; string host = rbHost != null && rbHost.Text.Trim().Length > 0 ? rbHost.Text.Trim() : "1.1.1.1";
        ShowGameParts(); gmLoadText.Text = "Step 1 of 2: measuring your quiet ping...";
        Func<bool> stop = () => gmCancel || run != gmRun;
        List<LoadLag.Load> loads = new List<LoadLag.Load>(); object lk = new object(); Stopwatch w = new Stopwatch(); bool over = false;
        double downSec = 0, upSec = 0, quiet = 0;
        Thread th = new Thread(() =>
        {
            try
            {
                IPAddress ip; if (!IPAddress.TryParse(host, out ip)) ip = Dns.GetHostAddresses(host)[0];
                IPAddress router = RouterAddress(); const int max = 150; double[] at = new double[max * 20];
                w.Start();
                Thread watch = new Thread(() =>
                {
                    Queue<double[]> q = new Queue<double[]>(); bool opened = false;
                    while (!stop() && !Volatile.Read(ref over))
                    {
                        long rx, tx; double t = w.Elapsed.TotalSeconds;
                        if (ReadTraffic(out rx, out tx))
                        {
                            q.Enqueue(new double[] { t, rx, tx }); while (q.Count > 5) q.Dequeue(); // speed over about the last second
                            double[] a = q.Peek(); double dt = t - a[0];
                            if (dt > 0.2 && rx >= a[1] && tx >= a[2])
                            {
                                LoadLag.Load l = new LoadLag.Load { T = t - dt / 2, Down = (rx - a[1]) * 8 / dt / 1e6, Up = (tx - a[2]) * 8 / dt / 1e6 };
                                lock (lk) loads.Add(l);
                                if (t > LoadLag.IdleSec)
                                {
                                    int ph = LoadLag.Phase(l, 5, 1); if (ph == 1) downSec += 0.25; if (ph == 2) upSec += 0.25; quiet = ph == 0 ? quiet + 0.25 : 0;
                                    if (downSec >= 5 && upSec >= 5 && quiet >= 3) gmLoadEnd = true; // the speed test is finished
                                }
                            }
                            else if (rx < a[1] || tx < a[2]) q.Clear(); // the counter started over
                        }
                        if (!opened && t >= LoadLag.IdleSec) { opened = true; Ui(() => { if (stop()) return; try { OpenSpeedTest(); } catch { gmLoadText.Text = "Couldn't open your browser. Open speedtest.net yourself and press GO."; } }); }
                        if (opened) { string m = "Step 2 of 2: press GO on speedtest.net and let it finish.  Seen so far: download " + (int)downSec + " s, upload " + (int)upSec + " s"; Ui(() => { if (!stop() && gmLoading) gmLoadText.Text = m; }); }
                        Thread.Sleep(250);
                    }
                });
                watch.IsBackground = true; watch.Start();
                NetResult r = NetResult.Measure(ip, router, max, s => { }, stop, () => gmLoadEnd, at);
                Volatile.Write(ref over, true); watch.Join(2000);
                if (r == null || stop()) return;
                LoadLag res; lock (lk) res = LoadLag.From(r.Rtt, r.Router, at, loads);
                Ui(() => { if (!stop()) LoadDone(res); });
            }
            catch (Exception ex) { Volatile.Write(ref over, true); string m = ex.Message; Ui(() => { if (stop()) return; gmBusy = gmLoading = false; gmLoadText.Text = "Couldn't run the test: " + m; ShowGameParts(); }); }
        });
        th.IsBackground = true; th.Start();
    }
    void LoadDone(LoadLag r)
    {
        gmBusy = gmLoading = false; ShowGameParts(); gmLoadText.Text = r.Verdict();
        for (int k = 0; k < 3; k++)
        {
            bool has = r.Has(k); Color bad = has && k > 0 && r.Rise(k) >= 30 ? RedC : Ink;
            gmLoadCells[1, k].Text = !has ? "-" : F0(r.Ping[k]) + " ms" + (k > 0 ? " (+" + F0(r.Rise(k)) + ")" : ""); gmLoadCells[1, k].ForeColor = bad;
            gmLoadCells[2, k].Text = !has ? "-" : F0(r.Worst[k]) + " ms";
            gmLoadCells[3, k].Text = !has ? "-" : F0(r.Lost[k]) + "%"; gmLoadCells[3, k].ForeColor = has && r.Lost[k] >= 2 ? RedC : Ink;
            gmLoadCells[4, k].Text = !has ? "-" : r.Router[k] < 0 ? "no reply" : r.Router[k] < 1 ? "under 1 ms" : F0(r.Router[k]) + " ms";
            gmLoadCells[5, k].Text = k == 0 || !has ? "-" : F0(r.Mbps[k]) + " Mbps";
        }
    }
    static string TryPause() { try { return DownloadPause.TurnOn(); } catch (Exception ex) { return "Couldn't pause: " + ex.Message; } }

    void GameDone(string host)
    {
        gmBusy = false; gmState.ForeColor = Ink;
        gmState.Text = gmOn ? "On. Keep Desync Killer open (the tray is fine) while you play. Turn it off when you're done." : "Tested " + host + ". Game mode is off.";
        ShowGameParts(); ShowGameResult(); RefreshApps(); RefreshAdvice();
    }

    void ShowGameParts()
    {
        gmBtn.Text = gmOn ? "Turn off Game mode" : gmBusy ? "Cancel" : "Turn on Game mode";
        gmBtn.BackColor = gmOn ? BG : RedC; gmBtn.ForeColor = gmOn ? Ink : Color.White; gmBtn.FlatAppearance.BorderColor = gmOn ? Ink : RedC;
        gmTest.Text = gmOn ? "Test again" : "Test only"; gmTest.Enabled = !gmBusy;
        gmWifiBox.AutoCheck = gmPauseBox.AutoCheck = !gmOn && !gmBusy; // not Enabled = false: Windows would draw the text in black
        gmWifiBox.ForeColor = gmPauseBox.ForeColor = gmOn || gmBusy ? Grey : Ink;
        gmFair.Visible = gmOn && wifi.On; gmFair.Enabled = !gmBusy;
        gmLoadBtn.Text = gmLoading ? "Finish now" : "Start load test"; gmLoadBtn.Enabled = gmLoading || !gmBusy;
        gmWifiLbl.Text = gmOn ? gmWifiText.TrimEnd('.', ' ') + "." : "Both can cause ping spikes. Only matters on Wi-Fi, and it's undone when you turn Game mode off.";
        gmPauseLbl.Text = !gmOn ? "Needs admin permission. Downloads start again when you turn Game mode off or close the app." : PauseText();
    }
    string PauseText()
    {
        if (gmPauseErr != null) return gmPauseErr.TrimEnd('.', ' ') + ".";
        if (!DownloadPause.HelperAlive) return "Not paused: the helper isn't running.";
        return DownloadPause.AllStopped() ? "Paused (checked with Windows)." : "Pausing... If this doesn't change, Windows isn't allowing it right now.";
    }

    // the honest answer: helped, made no difference, or got worse
    static string GameVerdict(NetResult a, NetResult b, bool on, out int good)
    {
        good = 0;
        if (a == null) return "No test yet.";
        NetResult l = b ?? a;
        if (l.Dead) { good = -1; return "No replies at all. That server may not answer pings, or you're offline. Set the server address in Rubber-band check; 1.1.1.1 works for most people."; }
        string cause = l.Cause(); if (cause.Length > 0) cause = "\r\n" + cause;
        if (b == null)
            return l.Clean ? "Your connection is steady. There's little or nothing for Game mode to fix, so any desync is most likely the game, its server or the other player."
                : "Your connection isn't fully steady: " + F0(l.LatePct) + "% of packets were late or lost." + cause;
        if (a.Dead) return "The first test got no replies, so there's nothing to compare with.";
        int c = NetResult.Compare(a, b); good = c;
        if (c > 0)
        {
            string how = a.LatePct - b.LatePct >= 0.5 ? "late packets went from " + F0(a.LatePct) + "% to " + F0(b.LatePct) + "%"
                : a.Ping - b.Ping >= 1 ? "your usual ping went from " + F0(a.Ping) + " to " + F0(b.Ping) + " ms" : "your ping jumps around less (jitter " + F0(a.Jitter) + " to " + F0(b.Jitter) + " ms)";
            return "Your connection got better: " + how + "." + (b.Clean ? " It's steady now." : cause);
        }
        if (c == 0 && Math.Abs(b.LatePct - a.LatePct) >= 3)
            return "Not a clear result: late packets went from " + F0(a.LatePct) + "% to " + F0(b.LatePct) + "%, but they came in short bursts, which can be chance. Press Test again" + (on ? ", or run the fair Wi-Fi test." : ".") + cause;
        if (c < 0) return "It got worse, not better. Something else may have started using your internet, or your connection just changed. Press Test again." + cause;
        if (a.Clean && b.Clean) return "No real change, because your connection was already steady. There's nothing left to fix in your connection: any desync is most likely the game, its server or the other player.";
        return "No real change: about as many late packets as before, so these settings aren't what's causing them." + cause;
    }

    void ShowGameResult()
    {
        int good; gmVerdict.Text = gmBusy && gmBefore == null ? "Testing..." : gmBusy && gmOn && gmNow == null ? "Testing again..." : GameVerdict(gmBefore, gmNow, gmOn, out good);
        for (int c = 0; c < 2; c++)
        {
            NetResult r = c == 0 ? gmBefore : gmNow; bool no = r == null || r.Dead;
            gmCells[1, c].Text = no ? "-" : F0(r.Ping) + " ms"; gmCells[2, c].Text = no ? "-" : F0(r.Jitter) + " ms";
            gmCells[3, c].Text = r == null ? "-" : F0(r.LatePct) + "%"; gmCells[4, c].Text = r == null ? "-" : F0(r.LostPct) + "%";
            gmCells[5, c].Text = no ? "-" : r.RouterOk ? (r.RouterPing < 1 ? "under 1 ms" : F0(r.RouterPing) + " ms") : "no reply";
            gmCells[3, c].ForeColor = r != null && r.LatePct >= 1 ? RedC : Ink; gmCells[4, c].ForeColor = r != null && r.LostPct > 0 ? RedC : Ink;
        }
        gmChart.Invalidate();
    }

    void PaintGame(object s, PaintEventArgs e)
    {
        Graphics g = e.Graphics; int W = gmChart.Width, H = gmChart.Height, gap = Px(20), w = (W - gap) / 2, top = Px(20), h = H - top - Px(4);
        double mx = 40; foreach (NetResult r in new[] { gmBefore, gmNow }) if (r != null) foreach (double x in r.Rtt) mx = Math.Max(mx, x * 1.1); // same scale for both
        mx = Math.Min(mx, 500);
        using (SolidBrush gb = new SolidBrush(Grey)) using (SolidBrush ib = new SolidBrush(Ink)) using (SolidBrush rb2 = new SolidBrush(RedC)) using (Pen lp = new Pen(LineC)) using (Font f = new Font("Segoe UI", 8.5f))
            for (int c = 0; c < 2; c++)
            {
                NetResult r = c == 0 ? gmBefore : gmNow; int x0 = c * (w + gap);
                g.DrawString((c == 0 ? "Before" : "Now") + ": every ping, top = " + Math.Round(mx) + " ms, red = late or lost", f, gb, x0, 0);
                g.DrawLine(lp, x0, top + h, x0 + w, top + h); g.DrawLine(lp, x0, top, x0 + w, top);
                if (r == null) continue;
                float bw = (float)w / r.Rtt.Length;
                for (int i = 0; i < r.Rtt.Length; i++)
                {
                    double v = r.Rtt[i]; bool bad = v < 0 || v > r.Ping + 10; float bh = (float)((v < 0 ? mx : Math.Min(mx, Math.Max(1, v))) / mx * h);
                    g.FillRectangle(bad ? rb2 : ib, x0 + i * bw, top + h - bh, Math.Max(1, bw * 0.7f), bh);
                }
            }
    }

    // ---------- apps using the internet ----------
    void RefreshApps()
    {
        ThreadPool.QueueUserWorkItem(o =>
        {
            List<NetApp> l = null; try { l = NetApps.List(); } catch { }
            Ui(() => ShowApps(l));
        });
    }
    void ShowApps(List<NetApp> l)
    {
        gmApps.SuspendLayout();
        List<Control> oldC = new List<Control>(); foreach (Control c in gmApps.Controls) oldC.Add(c);
        gmApps.Controls.Clear(); foreach (Control c in oldC) c.Dispose();
        gmApps.RowStyles.Clear(); int n = l == null ? 0 : Math.Min(12, l.Count); gmApps.RowCount = Math.Max(1, n);
        for (int i = 0; i < n; i++)
        {
            NetApp a = l[i]; gmApps.RowStyles.Add(new RowStyle(SizeType.Absolute, Px(38)));
            gmApps.Controls.Add(new Label { Text = a.Name, UseMnemonic = false, Font = new Font("Segoe UI", 10.5f, FontStyle.Bold), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0), AutoEllipsis = true }, 0, i);
            gmApps.Controls.Add(new Label { Text = a.Conns + (a.Conns == 1 ? " connection" : " connections") + (a.Note.Length > 0 ? ".  " + a.Note : ""), ForeColor = Grey, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0), AutoEllipsis = true }, 1, i);
            if (!a.Game) { Button b = Btn("Close"); b.FlatAppearance.BorderSize = 1; b.Margin = new Padding(0, Px(2), 0, Px(2)); b.MinimumSize = new Size(Px(80), Px(32)); b.Click += (s, e) => CloseApp(a); gmApps.Controls.Add(b, 2, i); }
        }
        gmAppInfo.Text = l == null ? "Couldn't read the list of connections from Windows." : n == 0 ? "No other apps have open connections." : "Windows' own services aren't shown. A connection on its own doesn't mean the app is using much.";
        gmApps.ResumeLayout();
    }
    void CloseApp(NetApp a)
    {
        if (MessageBox.Show(this, "Close " + a.Name + "?\n\nSave anything you're working on in it first.", "Desync Killer", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        gmAppInfo.Text = "Closing " + a.Name + "...";
        ThreadPool.QueueUserWorkItem(o =>
        {
            foreach (Process p in NetApps.Procs(a.Key)) { try { p.CloseMainWindow(); } catch { } p.Dispose(); } // the same as clicking its X
            bool left = true;
            for (int i = 0; i < 25 && left; i++) { Thread.Sleep(200); List<Process> ps = NetApps.Procs(a.Key); left = ps.Count > 0; foreach (Process p in ps) p.Dispose(); }
            if (left) Ui(() =>
            {
                if (MessageBox.Show(this, a.Name + " is still running, maybe in the tray or asking you to save.\n\nForce it to close? Anything unsaved in it will be lost.", "Desync Killer", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    foreach (Process p in NetApps.Procs(a.Key)) { try { p.Kill(); } catch { } p.Dispose(); }
                RefreshApps();
            });
            else Ui(RefreshApps);
        });
    }

    void UpdateSpeed() // real traffic counters of the network adapters in use
    {
        if (gmSpeedBusy) return; gmSpeedBusy = true;
        ThreadPool.QueueUserWorkItem(o =>
        {
            long rx = 0, tx = 0; bool ok = false;
            try { foreach (NetworkInterface ni in ActiveAdapters()) { IPv4InterfaceStatistics st = ni.GetIPv4Statistics(); rx += st.BytesReceived; tx += st.BytesSent; ok = true; } } catch { ok = false; }
            double now = sw.Elapsed.TotalMilliseconds;
            Ui(() =>
            {
                double ms = now - gmSpeedAt;
                if (ok && gmRx >= 0 && rx >= gmRx && tx >= gmTx && ms > 200 && ms < 10000)
                {
                    double d = (rx - gmRx) * 8 / ms / 1000, u = (tx - gmTx) * 8 / ms / 1000;
                    gmSpeed.Text = "Your whole PC right now: " + d.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps down, " + u.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps up";
                    gmSpeed.ForeColor = d > 5 || u > 2 ? RedC : Ink;
                }
                gmRx = ok ? rx : -1; gmTx = tx; gmSpeedAt = now;
            });
            gmSpeedBusy = false;
        });
    }

    // ---------- Wave creator ----------
    readonly List<PointF> wpts = new List<PointF>(); // x 0..1 across one cycle, y -1..1
    double wFreq = 1, wSmooth = 0.3;
    const int MaxPoints = 50;
    DBPanel wEdit, wPrev; TrackBar wFreqBar, wSmoothBar; Label wFreqVal, wSmoothVal, wCount, wStatus; TextBox wName; ListBox wList;
    int wDrag = -1, wHover = -1;
    static string WavesDir { get { return Path.Combine(DataDir, "Waves"); } }

    // one cycle as 512 samples: straight lines between the points (wrapping around), then softened by the smoothness
    static double[] BuildTable(List<PointF> pts, double smooth)
    {
        const int N = 512; double[] t = new double[N];
        if (pts.Count == 0) return t;
        List<PointF> p = new List<PointF>(pts); p.Sort((a, b) => a.X.CompareTo(b.X));
        for (int i = 0; i < N; i++)
        {
            double x = (double)i / N;
            if (p.Count == 1) { t[i] = p[0].Y; continue; }
            int j = 0; while (j < p.Count && p[j].X <= x) j++;
            PointF a = j == 0 ? new PointF(p[p.Count - 1].X - 1, p[p.Count - 1].Y) : p[j - 1];
            PointF b = j == p.Count ? new PointF(p[0].X + 1, p[0].Y) : p[j];
            double f = b.X - a.X > 1e-9 ? (x - a.X) / (b.X - a.X) : 0;
            t[i] = a.Y + (b.Y - a.Y) * f;
        }
        int r = (int)Math.Round(smooth * 0.12 * N); // up to 12% of a cycle either side
        for (int pass = 0; pass < 2 && r > 0; pass++)
        {
            double[] o = new double[N]; double sum = 0;
            for (int k = -r; k <= r; k++) sum += t[((k % N) + N) % N];
            for (int i = 0; i < N; i++)
            {
                o[i] = sum / (2 * r + 1);
                sum += t[(i + r + 1) % N] - t[((i - r) % N + N) % N];
            }
            t = o;
        }
        return t;
    }

    void WaveChanged()
    {
        Sim.MyTable = BuildTable(wpts, wSmooth); Sim.MyFreq = wFreq;
        if (wCount != null) wCount.Text = wpts.Count + " / " + MaxPoints + " points";
        if (wEdit != null) { wEdit.Invalidate(); wPrev.Invalidate(); }
    }

    string WaveToText(string name)
    {
        List<string> L = new List<string>();
        if (name.Length > 0) L.Add("name=" + name);
        L.Add("freq=" + wFreq.ToString(CultureInfo.InvariantCulture));
        L.Add("smooth=" + wSmooth.ToString(CultureInfo.InvariantCulture));
        if (name.Length > 0) { L.Add("momentum=" + sim.Momentum.ToString(CultureInfo.InvariantCulture)); L.Add("bounce=" + sim.Bounce.ToString(CultureInfo.InvariantCulture)); }
        foreach (PointF q in wpts) L.Add("p=" + q.X.ToString("0.####", CultureInfo.InvariantCulture) + "," + q.Y.ToString("0.####", CultureInfo.InvariantCulture));
        return string.Join("\r\n", L.ToArray());
    }

    void WaveFromText(string text)
    {
        wpts.Clear();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim(); int eq = line.IndexOf('='); if (eq < 0) continue;
            string k = line.Substring(0, eq), v = line.Substring(eq + 1); double d;
            if (k == "freq" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) wFreq = Math.Max(0.1, Math.Min(20, d));
            else if (k == "smooth" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) wSmooth = Math.Max(0, Math.Min(1, d));
            else if (k == "momentum" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) { sim.Momentum = Math.Max(0, Math.Min(1, d)); if (momBar != null) momBar.Value = (int)Math.Round(sim.Momentum * 100); }
            else if (k == "bounce" && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) { sim.Bounce = Math.Max(0, Math.Min(1, d)); if (bounceBar != null) bounceBar.Value = (int)Math.Round(sim.Bounce * 100); }
            else if (k == "p" && wpts.Count < MaxPoints)
            {
                string[] xy = v.Split(','); double x, y;
                if (xy.Length == 2 && double.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x) && double.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y))
                    wpts.Add(new PointF((float)Math.Max(0, Math.Min(0.9999, x)), (float)Math.Max(-1, Math.Min(1, y))));
            }
        }
        if (wFreqBar != null) { wFreqBar.Value = (int)Math.Round(wFreq * 10); wSmoothBar.Value = (int)Math.Round(wSmooth * 100); }
        WaveChanged();
    }

    RectangleF EditArea() { float m = 40 * S; return new RectangleF(m, 16 * S, wEdit.ClientSize.Width - m - 16 * S, wEdit.ClientSize.Height - 40 * S); }
    PointF ToScreen(PointF q, RectangleF a) { return new PointF(a.X + q.X * a.Width, a.Y + (1 - q.Y) / 2 * a.Height); }
    int PointAt(Point m)
    {
        RectangleF a = EditArea(); int best = -1; double bd = 12 * S;
        for (int i = 0; i < wpts.Count; i++) { PointF sp = ToScreen(wpts[i], a); double d = Math.Sqrt(Math.Pow(sp.X - m.X, 2) + Math.Pow(sp.Y - m.Y, 2)); if (d < bd) { bd = d; best = i; } }
        return best;
    }
    PointF FromScreen(Point m)
    {
        RectangleF a = EditArea();
        return new PointF((float)Math.Max(0, Math.Min(0.9999, (m.X - a.X) / a.Width)), (float)Math.Max(-1, Math.Min(1, 1 - 2 * (m.Y - a.Y) / a.Height)));
    }

    Control BuildViewWave()
    {
        TableLayoutPanel v = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3 };
        v.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        v.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(330)));
        v.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        v.RowStyles.Add(new RowStyle(SizeType.Percent, 65));
        v.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        v.Controls.Add(new Label { Text = "Click to add a point (up to 50).  Drag a point to move it.  Right-click a point to delete it.  The graph is one cycle of the wave.", ForeColor = Grey, AutoSize = true, Margin = new Padding(0, 0, 0, Px(6)) }, 0, 0);

        wEdit = new DBPanel { Dock = DockStyle.Fill, BackColor = BG, Cursor = Cursors.Cross };
        wEdit.Paint += PaintWaveEdit;
        wEdit.MouseDown += (s, e) =>
        {
            int hit = PointAt(e.Location);
            if (e.Button == MouseButtons.Right) { if (hit >= 0) { wpts.RemoveAt(hit); wHover = -1; WaveChanged(); SaveSettings(); } return; }
            if (e.Button != MouseButtons.Left) return;
            if (hit >= 0) { wDrag = hit; return; }
            if (wpts.Count >= MaxPoints) { wStatus.Text = "That's the limit: 50 points. Right-click a point to delete it first."; return; }
            wpts.Add(FromScreen(e.Location)); wDrag = wpts.Count - 1; WaveChanged();
        };
        wEdit.MouseMove += (s, e) =>
        {
            if (wDrag >= 0 && wDrag < wpts.Count) { wpts[wDrag] = FromScreen(e.Location); WaveChanged(); return; }
            int h = PointAt(e.Location); if (h != wHover) { wHover = h; wEdit.Invalidate(); }
        };
        wEdit.MouseUp += (s, e) => { if (wDrag >= 0) { wDrag = -1; SaveSettings(); } };
        v.Controls.Add(wEdit, 0, 1);

        wPrev = new DBPanel { Dock = DockStyle.Fill, BackColor = BG };
        wPrev.Paint += PaintWavePreview;
        v.Controls.Add(wPrev, 0, 2);

        FlowLayoutPanel side = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(Px(14), 0, 0, 0) };
        v.Controls.Add(side, 1, 0); v.SetRowSpan(side, 3);
        int W = Px(300);
        side.Controls.Add(Heading("Wave creator"));
        wCount = new Label { AutoSize = true, ForeColor = Grey };
        side.Controls.Add(wCount);

        Func<string, int, int, int, TrackBar> slider = (label, min, max, val) =>
        {
            side.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, Px(12), 0, 0), Font = new Font("Segoe UI", 10f, FontStyle.Bold) });
            TrackBar tb = new TrackBar { Minimum = min, Maximum = max, Value = Math.Max(min, Math.Min(max, val)), TickStyle = TickStyle.None, AutoSize = false, Width = W, Height = Px(32), BackColor = BG };
            side.Controls.Add(tb);
            return tb;
        };
        wFreqBar = slider("Frequency (how fast it repeats)", 1, 200, (int)Math.Round(wFreq * 10));
        wFreqVal = new Label { AutoSize = true, ForeColor = Grey }; side.Controls.Add(wFreqVal);
        wFreqBar.ValueChanged += (s, e) => { wFreq = wFreqBar.Value / 10.0; wFreqVal.Text = wFreq.ToString("0.0", CultureInfo.InvariantCulture) + " cycles per second"; WaveChanged(); SaveSettings(); };
        wSmoothBar = slider("Smoothness", 0, 100, (int)Math.Round(wSmooth * 100));
        wSmoothVal = new Label { AutoSize = true, ForeColor = Grey }; side.Controls.Add(wSmoothVal);
        wSmoothBar.ValueChanged += (s, e) => { wSmooth = wSmoothBar.Value / 100.0; wSmoothVal.Text = wSmoothBar.Value + "% (0 = sharp corners, 100 = very smooth)"; WaveChanged(); SaveSettings(); };
        wFreqVal.Text = wFreq.ToString("0.0", CultureInfo.InvariantCulture) + " cycles per second";
        wSmoothVal.Text = wSmoothBar.Value + "% (0 = sharp corners, 100 = very smooth)";

        FlowLayoutPanel r1 = new FlowLayoutPanel { AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(0, Px(12), 0, 0) };
        Button use = Btn("Use in Desync sim");
        use.Click += (s, e) =>
        {
            if (wpts.Count == 0) { wStatus.Text = "Add some points first."; return; }
            lock (simLock) { sim.Move = 16; sim.Reset(); acc = 0; }
            SaveSettings(); SetMode(0);
            foreach (Control c in gFix0.Controls) foreach (Control cc in c.Controls) { ComboBox cb = cc as ComboBox; if (cb != null && cb.Items.Count == Sim.MoveNames.Length) cb.SelectedIndex = 16; }
        };
        Button clear = Btn("Clear"); clear.FlatAppearance.BorderSize = 1;
        clear.Click += (s, e) => { wpts.Clear(); WaveChanged(); SaveSettings(); };
        r1.Controls.Add(use); r1.Controls.Add(clear);
        side.Controls.Add(r1);

        side.Controls.Add(Heading("Save"));
        side.Controls.Add(new Label { Text = "Name your wave (it shows up in Saved waves and in the Desync sim's Movement list)", AutoSize = true, MaximumSize = new Size(W, 0), ForeColor = Grey });
        wName = new TextBox { Width = W, Font = new Font("Segoe UI", 11f), BackColor = Field, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle, Text = "" };
        side.Controls.Add(wName);
        Button save = Btn("Save wave"); save.Margin = new Padding(0, Px(6), 0, 0);
        save.Click += (s, e) => SaveWave();
        side.Controls.Add(save);
        side.Controls.Add(new Label { Text = "Saved waves", AutoSize = true, ForeColor = Grey, Margin = new Padding(0, Px(12), 0, Px(2)) });
        wList = new ListBox { Width = W, Height = Px(150), BackColor = Field, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 10.5f) };
        wList.DoubleClick += (s, e) => LoadWave();
        side.Controls.Add(wList);
        FlowLayoutPanel r2 = new FlowLayoutPanel { AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(0, Px(6), 0, 0) };
        Button load = Btn("Load"); load.FlatAppearance.BorderSize = 1; load.Click += (s, e) => LoadWave();
        Button del = Btn("Delete"); del.FlatAppearance.BorderSize = 1; del.Click += (s, e) => DeleteWave();
        Button folder = Btn("Open folder"); folder.FlatAppearance.BorderSize = 1; folder.Click += (s, e) => { try { Directory.CreateDirectory(WavesDir); Process.Start("explorer.exe", "\"" + WavesDir + "\""); } catch { } };
        r2.Controls.Add(load); r2.Controls.Add(del); r2.Controls.Add(folder);
        side.Controls.Add(r2);
        wStatus = new Label { AutoSize = true, MaximumSize = new Size(W, 0), ForeColor = Grey, Margin = new Padding(0, Px(8), 0, Px(20)) };
        side.Controls.Add(wStatus);

        RefreshWaveList();
        WaveChanged();
        return v;
    }

    static string SafeName(string n)
    {
        StringBuilder b = new StringBuilder();
        foreach (char c in n.Trim()) if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '.') b.Append(c);
        string r = b.ToString().Trim().Trim('.');
        return r.Length == 0 ? "My wave" : (r.Length > 60 ? r.Substring(0, 60) : r);
    }

    void RefreshWaveList()
    {
        if (wList == null) return;
        wList.Items.Clear();
        try
        {
            if (!Directory.Exists(WavesDir)) return;
            string[] files = Directory.GetFiles(WavesDir, "*.wave"); Array.Sort(files);
            foreach (string f in files) wList.Items.Add(Path.GetFileNameWithoutExtension(f));
        }
        catch { }
        if (moveCombo != null) // keep the Desync sim's Movement list in step with the saved waves
        {
            refreshingMoves = true;
            int sel = moveCombo.SelectedIndex;
            while (moveCombo.Items.Count > Sim.MoveNames.Length) moveCombo.Items.RemoveAt(moveCombo.Items.Count - 1);
            foreach (object o in wList.Items) moveCombo.Items.Add(SavedPrefix + o);
            moveCombo.SelectedIndex = sel < moveCombo.Items.Count ? sel : 16;
            refreshingMoves = false;
        }
    }

    void SaveWave()
    {
        if (wpts.Count == 0) { wStatus.Text = "Add some points first."; return; }
        if (wName.Text.Trim().Length == 0) { wStatus.Text = "Give your wave a name first, so it shows up in the lists."; wName.Focus(); return; }
        string name = SafeName(wName.Text);
        try
        {
            Directory.CreateDirectory(WavesDir);
            string path = Path.Combine(WavesDir, name + ".wave");
            bool existed = File.Exists(path);
            File.WriteAllText(path, WaveToText(name));
            RefreshWaveList();
            wList.SelectedItem = name;
            wStatus.Text = (existed ? "Updated \"" : "Saved \"") + name + "\" (" + wpts.Count + " points).";
        }
        catch (Exception ex) { wStatus.Text = "Couldn't save: " + ex.Message; }
    }

    void LoadWave()
    {
        if (wList.SelectedItem == null) { wStatus.Text = "Pick a saved wave in the list first."; return; }
        string name = (string)wList.SelectedItem;
        try { WaveFromText(File.ReadAllText(Path.Combine(WavesDir, name + ".wave"))); wName.Text = name; SaveSettings(); wStatus.Text = "Loaded \"" + name + "\"."; }
        catch (Exception ex) { wStatus.Text = "Couldn't load: " + ex.Message; }
    }

    void DeleteWave()
    {
        if (wList.SelectedItem == null) { wStatus.Text = "Pick a saved wave in the list first."; return; }
        string name = (string)wList.SelectedItem;
        if (MessageBox.Show(this, "Delete the saved wave \"" + name + "\"? This can't be undone.", "Desync Killer", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        try { File.Delete(Path.Combine(WavesDir, name + ".wave")); RefreshWaveList(); wStatus.Text = "Deleted \"" + name + "\"."; }
        catch (Exception ex) { wStatus.Text = "Couldn't delete: " + ex.Message; }
    }

    void PaintWaveEdit(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        RectangleF a = EditArea(); if (a.Width < 40 || a.Height < 40) return;
        using (SolidBrush fl = new SolidBrush(Color.FromArgb(22, 22, 22))) g.FillRectangle(fl, a);
        using (Pen grid = new Pen(Color.FromArgb(40, 40, 40)))
        using (Font f = new Font("Segoe UI", 8.5f)) using (SolidBrush gb = new SolidBrush(Grey))
        {
            for (int i = 0; i <= 10; i++) { float x = a.X + a.Width * i / 10; g.DrawLine(grid, x, a.Y, x, a.Bottom); }
            for (int i = 0; i <= 4; i++) { float y = a.Y + a.Height * i / 4; g.DrawLine(grid, a.X, y, a.Right, y); }
            using (Pen zero = new Pen(Color.FromArgb(80, 80, 80))) g.DrawLine(zero, a.X, a.Y + a.Height / 2, a.Right, a.Y + a.Height / 2);
            StringFormat rgt = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
            g.DrawString("fast", f, gb, a.X - 4, a.Y + 6, rgt); g.DrawString("0", f, gb, a.X - 4, a.Y + a.Height / 2, rgt); g.DrawString("back", f, gb, a.X - 4, a.Bottom - 6, rgt);
            StringFormat ctr = new StringFormat { Alignment = StringAlignment.Center };
            g.DrawString("start of cycle", f, gb, a.X + 40 * S, a.Bottom + 4, ctr); g.DrawString("end of cycle", f, gb, a.Right - 40 * S, a.Bottom + 4, ctr);
        }
        double[] tb = Sim.MyTable;
        if (wpts.Count >= 2)
        {
            List<PointF> p = new List<PointF>(wpts); p.Sort((q1, q2) => q1.X.CompareTo(q2.X));
            using (Pen lin = new Pen(Color.FromArgb(90, 90, 90), 1) { DashStyle = DashStyle.Dash })
            {
                List<PointF> sp = new List<PointF>();
                sp.Add(ToScreen(new PointF(0, (float)BuildTable(wpts, 0)[0]), a));
                foreach (PointF q in p) sp.Add(ToScreen(q, a));
                sp.Add(ToScreen(new PointF(1, (float)BuildTable(wpts, 0)[0]), a));
                g.DrawLines(lin, sp.ToArray());
            }
        }
        if (tb != null && wpts.Count > 0)
        {
            PointF[] cur = new PointF[tb.Length + 1];
            for (int i = 0; i <= tb.Length; i++) cur[i] = ToScreen(new PointF((float)i / tb.Length, (float)tb[i % tb.Length]), a);
            using (Pen wp = new Pen(RedC, 3 * S)) g.DrawLines(wp, cur);
        }
        using (SolidBrush pb = new SolidBrush(Ink)) using (Pen ring = new Pen(RedC, 2 * S))
            for (int i = 0; i < wpts.Count; i++)
            {
                PointF sp = ToScreen(wpts[i], a); float r = (i == wHover || i == wDrag ? 8 : 6) * S;
                g.FillEllipse(pb, sp.X - r, sp.Y - r, 2 * r, 2 * r);
                if (i == wHover || i == wDrag) g.DrawEllipse(ring, sp.X - r - 2, sp.Y - r - 2, 2 * r + 4, 2 * r + 4);
            }
        if (wpts.Count == 0)
            using (Font f = new Font("Segoe UI", 14f)) using (SolidBrush b = new SolidBrush(Grey))
                g.DrawString("Click anywhere here to start drawing your wave", f, b, new RectangleF(a.X, a.Y, a.Width, a.Height), new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
    }

    void PaintWavePreview(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        float L = 40 * S, T = 26 * S, w = wPrev.ClientSize.Width - L - 16 * S, h = wPrev.ClientSize.Height - T - 26 * S;
        if (w < 40 || h < 20) return;
        using (Font f = new Font("Segoe UI", 9f, FontStyle.Bold)) using (SolidBrush b = new SolidBrush(Ink))
            g.DrawString("Preview: 3 seconds at " + wFreq.ToString("0.0", CultureInfo.InvariantCulture) + " cycles per second", f, b, L, 4 * S);
        using (Pen grid = new Pen(LineC)) using (Font f = new Font("Segoe UI", 8.5f)) using (SolidBrush gb = new SolidBrush(Grey))
        {
            g.DrawLine(grid, L, T + h / 2, L + w, T + h / 2);
            StringFormat c = new StringFormat { Alignment = StringAlignment.Center };
            for (int sx = 0; sx <= 3; sx++) { float x = L + w * sx / 3; g.DrawLine(grid, x, T, x, T + h); g.DrawString(sx + " s", f, gb, x, T + h + 4, c); }
        }
        double[] tb = Sim.MyTable;
        if (tb == null || wpts.Count == 0) return;
        int n = (int)Math.Max(200, w);
        PointF[] pts = new PointF[n + 1];
        for (int i = 0; i <= n; i++)
        {
            double t = 3000.0 * i / n, x = ((t * wFreq / 1000) % 1) * tb.Length;
            int i0 = (int)x % tb.Length, i1 = (i0 + 1) % tb.Length;
            double v = tb[i0] + (tb[i1] - tb[i0]) * (x - Math.Floor(x));
            pts[i] = new PointF(L + w * i / n, (float)(T + (1 - v) / 2 * h));
        }
        using (Pen wp = new Pen(RedC, 2 * S)) g.DrawLines(wp, pts);
    }

    Control BuildViewSettings()
    {
        FlowLayoutPanel v = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(Px(4), Px(16), 0, Px(16)) };
        int W = Px(660);
        v.Controls.Add(new Label { Text = "Settings", Font = new Font("Segoe UI", 24f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, 0, 0, Px(10)) });
        Action<string, string, bool, Action<bool>> opt = (text, desc, val, set) =>
        {
            CheckBox cb = new CheckBox { Text = text, Checked = val, AutoSize = true, Font = new Font("Segoe UI", 11f, FontStyle.Bold), Margin = new Padding(Px(4), Px(8), 0, 0), Cursor = Cursors.Hand };
            cb.CheckedChanged += (s, e) => { set(cb.Checked); SaveSettings(); };
            v.Controls.Add(cb);
            v.Controls.Add(new Label { Text = desc, ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(Px(24), 0, 0, Px(6)) });
        };
        v.Controls.Add(new Label { Text = "Background and startup", Font = new Font("Segoe UI", 14f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, Px(6), 0, 0) });
        opt("Start Desync Killer when Windows starts", "Adds it to your startup apps. You can also turn it off later in Task Manager > Startup apps.", IsStartupOn(), on => SetStartup(on));
        opt("Start hidden in the system tray", "When it starts with Windows, it waits in the tray (bottom-right, by the clock) instead of opening a window.", setStartHidden, on => setStartHidden = on);
        opt("Watch my connection as soon as it starts with Windows", "Runs a Rubber-band check until you stop it: 1 ping per second, very light on your PC and network.", setBgMonitor, on => setBgMonitor = on);
        opt("Keep running in the tray when I close the window", "Close the window and it keeps watching. Right-click the tray icon and choose Exit to quit.", setCloseToTray, on => setCloseToTray = on);
        opt("Notify me when packet loss bursts happen", "A Windows notification, at most once every 2 minutes, so you know when your connection caused a rubber-band.", setNotify, on => setNotify = on);
        v.Controls.Add(new Label { Text = "Performance", Font = new Font("Segoe UI", 14f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, Px(16), 0, 0) });
        opt("Use multiple CPU cores", "Runs the simulation on its own core, separate from the window, and splits Shape match's cycle search across every core (" + Environment.ProcessorCount + " on this PC). Keeps the window smooth at high send rates.", Sim.MultiCore, on => { Sim.MultiCore = on; acc = 0; });
        v.Controls.Add(new Label { Text = "Saving", Font = new Font("Segoe UI", 14f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, Px(16), 0, 0) });
        opt("Save every connection check to a log file", "One CSV file per day in Documents\\Desync Killer, which opens in Excel. Your slider and fix settings are always saved automatically.", setLog, on => setLog = on);
        Button open = Btn("Open saved logs folder");
        open.Margin = new Padding(Px(4), Px(10), 0, 0);
        open.Click += (s, e) => OpenDataDir();
        v.Controls.Add(open);
        v.Controls.Add(new Label { Text = "Running in the background does not change your game or its network traffic. It watches and records your connection, so you can see whether rubber-banding comes from your connection or from the game.", ForeColor = Grey, AutoSize = true, MaximumSize = new Size(W, 0), Margin = new Padding(Px(4), Px(22), 0, 0) });
        return v;
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    public static int StartMode = 7;
    public static bool Background;
    public static double CpuWarnTest = -1; // testing aid: --cpuwarn=N lowers the warning threshold

    [STAThread]
    static void Main(string[] args)
    {
        foreach (string a in args)
        {
            if (a.StartsWith("--mode=")) int.TryParse(a.Substring(7), out StartMode);
            if (a == "--background") Background = true;
            if (a.StartsWith("--gm-helper=")) { DownloadPause.RunHelper(a.Substring(12)); return; }
            if (a.StartsWith("--cpuwarn=")) double.TryParse(a.Substring(10), NumberStyles.Float, CultureInfo.InvariantCulture, out CpuWarnTest);
        }
        try { if (Environment.OSVersion.Version.Major >= 6) SetProcessDPIAware(); } catch { }
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}
