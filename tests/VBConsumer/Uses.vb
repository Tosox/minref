' What a VB.NET project does with a C# library. VB reads metadata its own way, so each use below
' has to compile against the stub exactly as against the real FeatureLib:
' - an Overrides must repeat the optional default of the member it overrides (BC30307 otherwise),
' - extension methods are found only in assemblies (and types) marked [Extension],
' - indexers are default properties, found through [DefaultMember],
' - WithEvents/Handles binds the event's add and remove accessors,
' - project-level Imports (the .vbproj) need their namespace, like C#'s using.

Option Strict On

Imports FeatureLib

Public Class Shape
    Inherits Base
    Implements IThing

    Public Sub New()
        MyBase.New(3)
    End Sub

    Public Overrides Function Abstract() As Integer
        Return 1
    End Function

    Public Overrides ReadOnly Property AbstractProperty As Integer
        Get
            Return 2
        End Get
    End Property

    Public Overrides Function Describe(Optional detail As Integer = 1) As String
        Return detail.ToString()
    End Function

    Private Function ExplicitPart() As Integer Implements IThing.Explicit
        Return 3
    End Function

    Private Sub ImplicitPart() Implements IThing.Implicit
    End Sub
End Class

Public Module Uses
    Private WithEvents _events As New Events()

    Private Sub OnChanged(sender As Object, e As ChangedEventArgs) Handles _events.Changed
    End Sub

    Private Sub OnGlobal()
    End Sub

    Public Function Run() As String
        ' Default properties, one renamed by [IndexerName].
        Dim indexed As New Indexed()
        indexed(1) = indexed(2)
        Dim renamed As New Renamed()
        Dim cell = renamed(1, 2)
        Dim derived As New Derived()
        Dim keyed = derived(1, "k")

        ' Extension methods.
        Dim value As Integer = 21
        Dim twice = value.Twice()

        ' Every optional default is compiled into the caller; constants and enum values are inlined.
        Dim optionalCall = Methods.Optional()
        Dim answer = Constants.Answer + CInt(Color.Blue)

        AddHandler Events.Global, AddressOf OnGlobal
        _events.Raise()

        Dim leaf As Base = New Leaf()
        Return leaf.Describe() & keyed & (indexed(0) + cell + twice + optionalCall + answer + New Shape().Abstract()).ToString()
    End Function
End Module
