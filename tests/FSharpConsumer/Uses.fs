module Uses

// What an F# project does with a C# library. Every use has to compile against the stub exactly as
// against the real FeatureLib: F# reads metadata its own way - it checks overrides and interface
// implementations itself, inlines .NET literals, fills in optional and caller-info arguments.

open System
open FeatureLib

/// Inherits an abstract class and implements an interface: overrides leave no member reference.
type Shape() =
    inherit Base(3)
    override _.Abstract() = 1
    override _.AbstractProperty = 2
    override _.Describe(detail: int) = string detail
    interface IThing with
        member _.Explicit() = 3
        member _.Implicit() = ()

let thing =
    { new IThing with
        member _.Explicit() = 4
        member _.Implicit() = () }

// Literals and enum values are inlined.
let constants = Constants.Answer + int Constants.Byte + int Constants.Short
let flags = Permissions.Read ||| Permissions.Write
let colour = Color.Blue
let sparse = int Sparse.High

// Classes, properties, indexers, events.
let derived () =
    let d = Derived("name")
    d.Value <- 5
    d.add_Fired(Action(fun () -> ()))   // an Action event is "non-standard" to F#: the accessor it is
    d.[0, "key"], d.Abstract(), d.Virtual(), d.NonVirtual(), (d :> IThing).Explicit()

let leaf = Leaf().Describe()

// Struct operators and conversions.
let points =
    let a = Point(1, 2)
    let b: Point = Point.op_Implicit 5
    a + b, -a, a = b, (Point.op_Explicit a: int)

// Optional, caller-info, params, byref.
let calls () =
    let mutable a = 1
    let mutable b = 0
    let c = 3
    Methods.RefOutIn(&a, &b, &c)
    Methods.Optional(), Methods.Optional(2, c = Color.Red), Methods.Caller(), Methods.Params(1, 2, 3), b

// Overloads and generics.
let overloads = Methods.Overload 1, Methods.Overload 1L, Methods.Overload "s", Methods.Overload(box 1)
let generics = Methods.Reference "x", Methods.Value<int>(), Methods.Create<Derived>(), Methods.Size<int>()

// Struct tuples, tasks, delegates.
let tuple =
    let struct (count, name) = Methods.Tuple()
    count, name

let task = Methods.Async().Result
let transformer = Transformer<int, string>(fun x -> string x)
let transformed = transformer.Invoke 3
