using System;
using System.ComponentModel;
using Kingdee.BOS.Core.Bill.PlugIn;
using Kingdee.BOS.Core.DynamicForm.PlugIn.Args;
using Kingdee.BOS.Orm.DataEntity;
using Kingdee.BOS.Util;
using Newtonsoft.Json;

namespace Ben.HL.Bill.BusinessPlugIn
{
    [HotUpdate]
    [Description("退料申请单审核推送WMS-Ben")]
    public class PushPurMtrlReturnAppToWMS : AbstractBillPlugIn
    {
        private WmsApiClient _pushService = new WmsApiClient();

        public override void AfterDoOperation(AfterDoOperationEventArgs e)
        {
            base.AfterDoOperation(e);

            if (e.Operation.Operation.Equals("Audit", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    DynamicObject billObj = this.Model.DataObject;
                    if (billObj == null)
                    {
                        ShowClientMessage("没有找到需要推送的单据数据");
                        return;
                    }

                    // 只有上游单据为收料通知单的退料单才推送WMS
                    if (!PurMtrlReturnPushService.ExistsSrcReceiveLink(billObj))
                    {
                        ShowClientMessage("上游单据非收料通知单，跳过推送WMS");
                        return;
                    }

                    PurMtrlReturnAppSaveRequestModel request = PurMtrlReturnPushService.BuildRequest(billObj, this.Context);
                    if (request.FDetailEntity.Count == 0)
                    {
                        ShowClientMessage("无2010拣货仓有效分录，跳过推送WMS");
                        return;
                    }

                    string jsonData = JsonConvert.SerializeObject(request, new JsonSerializerSettings
                    {
                        NullValueHandling = NullValueHandling.Ignore,
                        Formatting = Formatting.Indented
                    });

                    IntegrationConfig config = IntegrationConfig.Load();
                    string response = _pushService.CallWmsApi(config.WmsPurMtrlReturnApiUrl, jsonData);
                    ShowClientMessage(string.Format("WMS接口返回：{0}", response));
                }
                catch (Exception ex)
                {
                    ShowClientMessage(string.Format("推送WMS异常：{0}", ex.Message));
                }
            }
        }

        private void ShowClientMessage(string message)
        {
            if (this.View != null)
            {
                this.View.ShowMessage(message);
            }
        }
    }
}
