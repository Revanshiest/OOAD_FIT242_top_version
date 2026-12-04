namespace SpaceBattle.Lib.Test;

public class TypeNameFormatterTests
{
    public class Outer<T>
    {
        public class Inner<U> { }
        public class PlainInner { }
    }

    public class NonGenericOuter
    {
        public struct NestedStruct { }
    }

    [Fact]
    public void Format_HandlesPrimitivesAndVoid()
    {
        Assert.Equal("void", TypeNameFormatter.Format(typeof(void)));
        Assert.Equal("T", TypeNameFormatter.Format(typeof(List<>).GetGenericArguments()[0]));
        Assert.Equal("System.Int32", TypeNameFormatter.Format(typeof(int)));
        Assert.Equal("System.String", TypeNameFormatter.Format(typeof(string)));
    }

    [Fact]
    public void Format_HandlesNullableValueTypes()
    {
        Assert.Equal("System.Int32?", TypeNameFormatter.Format(typeof(int?)));
        Assert.Equal("System.DateTime?", TypeNameFormatter.Format(typeof(DateTime?)));
    }

    [Fact]
    public void Format_HandlesArrays()
    {
        Assert.Equal("System.Int32[]", TypeNameFormatter.Format(typeof(int[])));
        Assert.Equal("System.String[,]", TypeNameFormatter.Format(typeof(string[,])));
    }

    [Fact]
    public void Format_HandlesGenerics()
    {
        Assert.Equal("System.Collections.Generic.List<System.Int32>", TypeNameFormatter.Format(typeof(List<int>)));
        Assert.Equal(
            "System.Collections.Generic.Dictionary<System.String, System.Collections.Generic.List<System.Int32>>",
            TypeNameFormatter.Format(typeof(Dictionary<string, List<int>>)));
    }

    [Fact]
    public void Format_HandlesNestedAndNestedGenericTypes()
    {
        Assert.Equal(
            "SpaceBattle.Lib.Test.TypeNameFormatterTests.NonGenericOuter.NestedStruct",
            TypeNameFormatter.Format(typeof(NonGenericOuter.NestedStruct)));

        Assert.Equal(
            "SpaceBattle.Lib.Test.TypeNameFormatterTests.Outer<System.Int32>.Inner<System.String>",
            TypeNameFormatter.Format(typeof(Outer<int>.Inner<string>)));

        Assert.Equal(
            "SpaceBattle.Lib.Test.TypeNameFormatterTests.Outer<System.Int32>.PlainInner",
            TypeNameFormatter.Format(typeof(Outer<int>.PlainInner)));
    }
}
