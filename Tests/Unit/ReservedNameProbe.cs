namespace Esiur;

// A class whose TypeDef name is the well-known Esiur.QuantizedTensor (namespace, then name),
// nested so that it does not hide Esiur.Data.QuantizedTensor from the tests.
public static class ReservedNameProbe
{
    public class QuantizedTensor : Esiur.Data.IRecord
    {
    }
}
