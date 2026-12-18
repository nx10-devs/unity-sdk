using UnityEngine;

namespace NX10Legacy
{
    [System.Serializable]
    public class DataRequestData
    {
        public string requestUrl;
    }

    [System.Serializable]
    public class RootDataRequestResponse
    {
        public string status;
        public DataRequestData data;
    }
}
