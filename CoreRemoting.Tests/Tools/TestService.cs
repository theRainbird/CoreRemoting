using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoreRemoting.RemoteDelegates;
using CoreRemoting.Tests.ExternalTypes;
using DryIoc;

namespace CoreRemoting.Tests.Tools;

public class TestService : ITestService
{

    private int _counter;

    public Func<object, object> TestMethodFake { get; set; }

    public Action OneWayMethodFake { get; set; }

    public Action<DataClass> TestExternalTypeParameterFake { get; set; }

    public event Action ServiceEvent;

    public event ServerEventHandler CustomDelegateEvent;

    public event EventHandler<HeavyweightObjectSimulator> HeavyEvent;

    public event EventHandler<SessionEventArgs> SessionEvent;

    public object TestMethod(object arg)
    {
        return TestMethodFake?.Invoke(arg);
    }

    public object LongRunnigTestMethod(int timeout)
    {
        Thread.Sleep(timeout);
        return TestMethodFake?.Invoke(timeout);
    }

    public Action<string> LastReceivedDelegate { get; set; }

    public void TestMethodWithDelegateArg(Action<string> callback)
    {
        LastReceivedDelegate = callback;
        callback("test");
    }

    public void FireServiceEvent()
    {
        ServiceEvent?.Invoke();
    }

    public void FireCustomDelegateEvent()
    {
        CustomDelegateEvent?.Invoke(null);
    }

    public int FireHeavyEvents(params int[] delays)
    {
        HeavyweightObjectSimulator create(int d) => new(true)
        {
            SerializationDelay = d,
        };

        var args = delays.Select(create).ToArray();
        foreach (var arg in args)
        {
            HeavyEvent?.Invoke(null, arg);
        }

        return args.Length;
    }

    public void FireSessionEvent()
    {
        // parameterless ctor picks SessionID from RemotingSession.Current:
        // when fired via RPC, that's the calling session
        SessionEvent?.Invoke(null, new SessionEventArgs());
    }

    public void OneWayMethod()
    {
        OneWayMethodFake?.Invoke();
    }

    public void TestExternalTypeParameter(DataClass data)
    {
        TestExternalTypeParameterFake?.Invoke(data);
    }

    public string Echo(string text)
    {
        return text;
    }

    public string Reverse(string text)
    {
        return new string(text.Reverse().ToArray());
    }

    public void MethodWithOutParameter(out int counter)
    {
        _counter++;
        counter = _counter;
    }

    public bool BaseMethod()
    {
        return true;
    }

    public void Error(string text)
    {
        throw new Exception(text);
    }

    public async Task ErrorAsync(string text)
    {
        await Task.Delay(1).ConfigureAwait(false);
        Error(text);
    }

    public Task<string> EchoAsync(string text) =>
        Task.FromResult(text);

    public ValueTask<string> EchoValueTaskAsync(string text) =>
        new(text);

    public Task NoopAsync() =>
        Task.CompletedTask;

    private class NonSerializable : Exception
    {
        public NonSerializable(string message)
            : base(message)
        {
        }
    }

    public void NonSerializableError(string text, params object[] data)
    {
        var ex = new NonSerializable(text);

        foreach (var item in data)
            ex.Data[item] = item;

        throw ex;
    }

    public class NonSerializableObject(string text)
    {
        // This field contains a delegate, which NeoBinary cannot serialize by default
        private readonly Func<string> _throwingDelegate = () => throw new Exception(text);

        public string Text => throw new Exception(text);
    }

    public class ThrowingField(string text)
    {
        public string Value => throw new Exception(text);
    }

    public object NonSerializableReturnValue(string text)
    {
        return new NonSerializableObject(text);
    }

    public DataTable TestDt(DataTable dt, long num)
    {
        dt.Rows.Clear();
        return dt;
    }

    public (T, int) Duplicate<T>(T sample) where T : class
    {
        return sample switch
        {
            byte[] arr => (Dup(arr) as T, arr.Length * 2),
            int[] iarr => (Dup(iarr) as T, iarr.Length * 2 * sizeof(int)),
            string str => ((str + str) as T, str.Length * 2 * sizeof(char)),
            _ => throw new ArgumentOutOfRangeException(),
        };

        TItem[] Dup<TItem>(TItem[] arr)
        {
            var length = arr.Length;
            Array.Resize(ref arr, length * 2);
            Array.Copy(arr, 0, arr, length, length);
            return arr;
        }
    }

    private static TestService LastInstance { get; set; }

    public string Version => "1.0";

    public void SaveLastInstance() => LastInstance = this;

    public bool CheckLastSavedInstance() => LastInstance == this;

    public ComplexEchoObject EchoComplex(ComplexEchoObject obj)
    {
        return obj;
    }

}