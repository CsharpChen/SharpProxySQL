/**
 * ECharts 按需引入入口：仅注册仪表盘用到的折线图/饼图与必要组件，减小包体。
 * 默认导出 echarts 命名空间，供 useEChartsTheme 初始化；新增图表类型须在此注册。
 */
import * as echarts from 'echarts/core'
import { LineChart, PieChart } from 'echarts/charts'
import {
  GridComponent,
  TooltipComponent,
  LegendComponent,
  TitleComponent
} from 'echarts/components'
import { CanvasRenderer } from 'echarts/renderers'

// 新增图表/组件时同步加入此列表，否则运行时静默不渲染
echarts.use([
  LineChart,
  PieChart,
  GridComponent,
  TooltipComponent,
  LegendComponent,
  TitleComponent,
  CanvasRenderer
])

export default echarts
