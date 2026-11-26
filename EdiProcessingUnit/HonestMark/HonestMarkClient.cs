using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Security.Cryptography.X509Certificates;
using Newtonsoft.Json;

namespace EdiProcessingUnit.HonestMark
{
    public class HonestMarkClient
    {
        private static HonestMarkClient _instance;

        private WebService.ServiceManager _webService;
        private X509Certificate2 _certificate;
        private bool _isUuidToken = true;
        private string _token;
        private string _urlAddressHonestMark;
        private string _urlAddressHonestMarkNewVersion;

        private HonestMarkClient()
        {
            if (UtilitesLibrary.ConfigSet.Config.GetInstance().ProxyEnabled)
                _webService = new WebService.ServiceManager(UtilitesLibrary.ConfigSet.Config.GetInstance().ProxyAddress,
                    UtilitesLibrary.ConfigSet.Config.GetInstance().ProxyUserName,
                    UtilitesLibrary.ConfigSet.Config.GetInstance().ProxyUserPassword);
            else
                _webService = new WebService.ServiceManager();

            var fileController = new WebService.Controllers.FileController();
            _urlAddressHonestMark = fileController.GetApplicationConfigParameter<string>(System.Reflection.Assembly.GetExecutingAssembly().GetName().Name, "UrlAddressHonestMark");
            _urlAddressHonestMarkNewVersion = fileController.GetApplicationConfigParameter<string>(System.Reflection.Assembly.GetExecutingAssembly().GetName().Name, "UrlAddressHonestMarkNewVersion");
        }

        public static HonestMarkClient GetInstance()
        {
            if (_instance == null)
                _instance = new HonestMarkClient();

            return _instance;
        }

        public bool Authorization(X509Certificate2 certificate, EdiProcessingUnit.Edo.Models.Kontragent organization = null)
        {
            HonestMarkTokenCache cache;

            if(organization == null || string.IsNullOrEmpty(organization?.EmchdId))
                cache = new HonestMarkTokenCache().Load(certificate.Thumbprint);
            else
                cache = new HonestMarkTokenCache().Load($"{organization.Inn}_{certificate.Thumbprint}");

            if (cache?.Token != null && cache?.TokenExpirationDate > DateTime.Now)
            {
                _token = cache.Token;
                _certificate = certificate;
                return true;
            }

            var authData = _webService.GetRequest<Models.AuthData>($"{_urlAddressHonestMark}/auth/key");

            var crypto = new Cryptography.WinApi.WinApiCryptWrapper(certificate);

            byte[] signedData = Encoding.UTF8.GetBytes(authData.Data);
            var signature = crypto.Sign(signedData, false);

            var authRequest = new Models.AuthRequest
            {
                Uid = authData.Uid,
                Data = Convert.ToBase64String(signature),
                UnitedToken = _isUuidToken
            };

            if (organization != null && !string.IsNullOrEmpty(organization?.EmchdId))
                authRequest.Inn = organization.Inn;

            var authRequestJson = JsonConvert.SerializeObject(authRequest);

            var result = _webService.PostRequest<Models.AuthResult>($"{_urlAddressHonestMark}/auth/simpleSignIn",
                authRequestJson, null, "application/json");

            if (result.ErrorMessage != null)
                throw new Exception($"Произошла ошибка с кодом {result.ErrorCode}:{result.ErrorMessage} /nОписание:{result.Description}");

            if (string.IsNullOrEmpty(result.Token) && string.IsNullOrEmpty(result.UuidToken))
                throw new Exception("Не удалось получить токен авторизации.");

            if(_isUuidToken && !string.IsNullOrEmpty(result.UuidToken))
                _token = result.UuidToken;
            else
                _token = result.Token;

            cache = new HonestMarkTokenCache()
            {
                Token = _token,
                TokenCreationDate = DateTime.Now,
                TokenExpirationDate = DateTime.Now.AddHours(10)
            };

            if(organization == null || string.IsNullOrEmpty(organization?.EmchdId))
                cache.Save(cache, certificate.Thumbprint);
            else
                cache.Save(cache, $"{organization.Inn}_{certificate.Thumbprint}");

            _certificate = certificate;

            return true;
        }

        public string CreateDocument(ProductGroupsEnum productGroup, DocumentFormatsEnum documentFormat, string codeDocType, IDocument documentData)
        {
            if (string.IsNullOrEmpty(_token) || _certificate == null)
                throw new Exception("Ошибка авторизации. Не определён токен либо сертификат пользователя.");

            var enumUtil = new UtilitesLibrary.Service.EnumUtil();
            var crypto = new Cryptography.WinApi.WinApiCryptWrapper(_certificate);

            var productGroupStr = enumUtil.GetEnumMemberAttrValue(productGroup);
            var documentFormatStr = enumUtil.GetEnumMemberAttrValue(documentFormat);

            var documentAsJson = JsonConvert.SerializeObject(documentData);
            var documentDataBytes = Encoding.UTF8.GetBytes(documentAsJson);
            var signature = crypto.Sign(documentDataBytes, true);

            var documentCreateRequestData = new Models.DocumentCreateRequest()
            {
                DocumentFormat = documentFormatStr,
                ProductDocument = Convert.ToBase64String(documentDataBytes),
                Signature = Convert.ToBase64String(signature),
                Type = codeDocType
            };
            var documentCreateRequestAsJson = JsonConvert.SerializeObject(documentCreateRequestData);

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var url = $"{_urlAddressHonestMark}/lk/documents/create?pg={productGroupStr}";
            var result = _webService.PostRequest(url, documentCreateRequestAsJson,
                null, "application/json", authData);

            var resultStatus = _webService.GetStatusCode();

            if(resultStatus != "200" && resultStatus != "201")
            {
                var error = JsonConvert.DeserializeObject<Models.DocumentCreateResponse>(result);

                throw new Exception($"Произошла ошибка с кодом {resultStatus}:\n" +
                    $"Описание ошибки: {error?.ErrorMessage ?? ""}");
            }

            return result;
        }

        public Models.ReprocessDocumentResponse ReprocessDocument(string docId)
        {
            var reprocessDocumentRequest = new { documentId = docId };
            var reprocessDocumentRequestAsJson = JsonConvert.SerializeObject(reprocessDocumentRequest);

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var url = $"{_urlAddressHonestMark}/document/reprocess";
            var result = _webService.PostRequest<Models.ReprocessDocumentResponse>(url, reprocessDocumentRequestAsJson, null, "application/json", authData);

            var resultStatus = _webService.GetStatusCode();

            if (resultStatus != "200" && resultStatus != "201")
            {
                throw new Exception($"Произошла ошибка с кодом {resultStatus}:\n" +
                    $"Описание ошибки: {result?.ErrorDescription ?? ""}");
            }

            return result;
        }

        public Models.MarkCodeInfo[] GetMarkCodesInfo(ProductGroupsEnum productGroup, string[] markCodes)
        {
            if (string.IsNullOrEmpty(_token) || _certificate == null)
                throw new Exception("Ошибка авторизации. Не определён токен либо сертификат пользователя.");

            string productGroupStr;

            if (productGroup == ProductGroupsEnum.None)
                productGroupStr = string.Empty;
            else
            {
                var enumUtil = new UtilitesLibrary.Service.EnumUtil();
                productGroupStr = $"?pg={enumUtil.GetEnumMemberAttrValue(productGroup)}";
            }

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var markCodesAsJson = JsonConvert.SerializeObject(markCodes);

            var markCodesInfos = _webService.PostRequest<Models.MarkCodeInfo[]>($"{_urlAddressHonestMark}/cises/info{productGroupStr}",
                markCodesAsJson, null, "application/json", authData);

            return markCodesInfos;
        }

        public Models.DocumentInfo GetDocumentInfo(ProductGroupsEnum productGroup, string docId)
        {
            var enumUtil = new UtilitesLibrary.Service.EnumUtil();
            var productGroupStr = enumUtil.GetEnumMemberAttrValue(productGroup);

            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var docInfo = _webService.GetRequest<Models.DocumentInfo>($"{_urlAddressHonestMarkNewVersion}/doc/{docId}/info?pg={productGroupStr}", authData);

            return docInfo;
        }

        public Models.DocumentEdoProcessResultInfo GetEdoDocumentProcessInfo(string docId)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var docInfo = _webService.GetRequest<Models.DocumentEdoProcessResultInfo>($"{_urlAddressHonestMark}/documents/edo/tpr/ud?fileId={docId}", authData);

            return docInfo;
        }

        public bool IsOrgRegistered(string inn)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var orgRegisteredInfo = _webService.GetRequest<Models.OrgRegistrationResponse[]>($"{_urlAddressHonestMark}/participants?inns={inn}", authData);
            return orgRegisteredInfo.FirstOrDefault()?.IsRegistered ?? false;
        }

        public List<Models.ProductInfo> GetGtinInfo(List<string> gtins)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            int block = 1000;
            int position = 0;

            var resultList = new List<Models.ProductInfo>();

            while (position < gtins.Count)
            {
                int length = gtins.Count - position > block ? block : gtins.Count - position;
                var gtinsStr = "{" + $"\"gtins\":[\"{string.Join("\",\"", gtins.Skip(position).Take(length))}\"]" + "}";
                var result = _webService.PostRequest<Models.Base.SearchResult<Models.ProductInfo>>($"{_urlAddressHonestMarkNewVersion}/product/info",
                    gtinsStr, null, "application/json", authData);

                if (!string.IsNullOrEmpty(result.ErrorCode))
                    throw new Exception($"Произошла ошибка с кодом {result.ErrorCode}");

                if (result.Results != null)
                    resultList.AddRange(result.Results);

                position += block;
            }
            return resultList;
        }

        public async Task<List<Models.ProductInfo>> GetGtinInfoAsync(List<string> gtins)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            int block = 1000;
            int position = 0;

            var resultList = new List<Models.ProductInfo>();

            while (position < gtins.Count)
            {
                int length = gtins.Count - position > block ? block : gtins.Count - position;
                var gtinsStr = "{" + $"\"gtins\":[\"{string.Join("\",\"", gtins.Skip(position).Take(length))}\"]" + "}";
                var result = await _webService.PostRequestAsync<Models.Base.SearchResult<Models.ProductInfo>>($"{_urlAddressHonestMarkNewVersion}/product/info",
                    gtinsStr, null, "application/json", authData);

                if (!string.IsNullOrEmpty(result.ErrorCode))
                    throw new Exception($"Произошла ошибка с кодом {result.ErrorCode}");

                if (result.Results != null)
                    resultList.AddRange(result.Results);

                position += block;
            }
            return resultList;
        }

        public List<Models.TnVedInfo> GetTnVedsListForProductGroups(List<ProductGroupsEnum> productGroups)
        {
            var authData = new Dictionary<string, string>();
            authData.Add("Authorization", $"Bearer {_token}");

            var enumUtil = new UtilitesLibrary.Service.EnumUtil();
            var productGroupsStr = productGroups.Select(productGroup => enumUtil.GetEnumMemberAttrValue(productGroup));

            var resultList = new List<Models.TnVedInfo>();
            int page = 0;
            Models.TnVedsListResponse result = null;

            do
            {
                var request = new Models.TnVedsListRequest
                {
                    ProductGroups = productGroupsStr.ToArray(),
                    Limit = 1000,
                    Page = page
                };

                var requestJson = JsonConvert.SerializeObject(request);

                result = _webService.PostRequest<Models.TnVedsListResponse>($"{_urlAddressHonestMarkNewVersion}/tn-ved/search",
                    requestJson, null, "application/json", authData);

                if (result != null)
                    resultList.AddRange(result.TnVeds);

                page++;
            }
            while (!(result?.Last ?? true));

            return resultList;
        }
    }
}
